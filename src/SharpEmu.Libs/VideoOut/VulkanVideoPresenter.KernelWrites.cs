// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using SharpEmu.Libs.Gpu.Pipelines;

internal static partial class VulkanVideoPresenter
{
    private sealed partial class Presenter : IKernelWriteStream
    {
        public KernelWriteRefusal TryPostKernelWrite(ulong address, ReadOnlySpan<uint> words) => KernelWritePolicy.TryPost(this, address, words);

        bool IKernelWriteStream.OnStreamThread => OnCommandThread && !OnResolveWorker;

        bool IKernelWriteStream.InCrossQueueOrderWindow =>
            InAnyCrossQueueOrderWindow() ||
            (_commandThreadQueueId >= 0 ? _guestPublications.HasQueue(_commandThreadQueueId) : _guestPublications.Count != 0);

        bool IKernelWriteStream.DefersOrderedWrites => true;

        bool IKernelWriteStream.HasPendingPublication(ulong address, ulong size) => _guestPublications.HasNonHeldWriteOverlap(address, size);

        bool IKernelWriteStream.HasPendingRange(ulong address, ulong size) => _commandThread!.HasPendingRange(address, size);

        bool IKernelWriteStream.HasPendingGpuWrite(ulong address, ulong size) => IsPendingOnCommandThread(address, size);

        bool IKernelWriteStream.HasImageBytes(ulong address, ulong size) => _bufferCache.MayHaveImageBytes(address, size);

        bool IKernelWriteStream.HasSurfaceMetadata(ulong address, ulong size) => _imageCache.MayOverlapMetadata(address, size);

        void IKernelWriteStream.PostWrite(ulong address, ReadOnlySpan<byte> data) =>
            _commandThread!.PostKernelWrite(address, data, _commandThreadQueueId);

        public bool TryPostWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words)
        {
            var refusal = PostWordCopy(destination, source, sourceWords, words);
            ShaderPipelineCache.NoteWordCopy(refusal, words * sizeof(uint));
            return refusal == KernelWriteRefusal.None;
        }

        private KernelWriteRefusal PostWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words)
        {
            if (destination == 0 || source == 0 || sourceWords == 0 || words == 0 || ((destination | source) & 3) != 0 ||
                words > Gpu.Buffers.GuestBufferCache.MaxHostCopyWords || sourceWords > Gpu.Buffers.GuestBufferCache.MaxHostCopyWords)
            {
                return KernelWriteRefusal.Unsupported;
            }

            var size = words * sizeof(uint);
            var sourceSize = Math.Min(sourceWords, words) * sizeof(uint);
            if (size > ulong.MaxValue - destination || sourceSize > ulong.MaxValue - source ||
                (source < destination + size && destination < source + sourceSize))
            {
                return KernelWriteRefusal.Unsupported;
            }

            var refusal = KernelWritePolicy.Check(this, destination, size);
            if (refusal == KernelWriteRefusal.Image && !_imageCache.QueryRegion(destination, size).ImageBytes)
            {
                refusal = _imageCache.MayOverlapMetadata(destination, size) ? KernelWriteRefusal.Metadata : KernelWriteRefusal.None;
            }

            if (refusal != KernelWriteRefusal.None)
            {
                return refusal;
            }

            // A copy of 64 KiB or more uses a pooled buffer, returned when its store lands or here when the copy is refused.
            var length = (int)size;
            var pooled = length >= StoreBufferPool.ClassBytes;
            var data = pooled ? StoreBufferPool.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
            if (!TryPeekResidentGuestBytes(source, data.AsSpan(0, (int)sourceSize)))
            {
                if (pooled)
                {
                    StoreBufferPool.Shared.Return(data);
                }

                if (RenderPhaseProfile.Enabled)
                {
                    ShaderPipelineCache.NoteWordCopyInput(
                        HasPendingMemoryPublication(source, sourceSize) ? 0
                        : !_guestMemory.CanRead(source, sourceSize) ? 1
                        : _commandThread!.HasPendingRange(source, sourceSize) ? 2
                        : IsPendingOnCommandThread(source, sourceSize) ? 3
                        : _bufferCache.HasGpuDirtyBytes(source, sourceSize) ? 4
                        : 5);
                }

                return KernelWriteRefusal.Input;
            }

            for (var filled = (int)sourceSize; filled < length;)
            {
                var count = Math.Min(filled, length - filled);
                data.AsSpan(0, count).CopyTo(data.AsSpan(filled));
                filled += count;
            }

            if (pooled)
            {
                _commandThread!.PostKernelPooledWrite(destination, data, length, _commandThreadQueueId);
            }
            else
            {
                _commandThread!.PostKernelOwnedWrite(destination, data, _commandThreadQueueId);
            }
            return KernelWriteRefusal.None;
        }

        // On the render thread at a kernel write's stream position: if the queue has earlier deferred
        // publications, keep guest memory untouched until they publish. GPU-dirty pages take the write
        // directly in the GPU buffer (staying GPU-owned at CurrentTick >= predecessor); CPU-owned pages
        // register a HeldWrite whose payload stays readable to workers/command thread and overlays GPU reads.
        internal bool TryDeferKernelWriteOnRenderThread(int queueId, ulong address, byte[] data, int length, bool pooled, long sequence)
        {
            var hasPending = queueId >= 0 ? _guestPublications.HasQueue(queueId) : _guestPublications.Count != 0;
            if (!hasPending)
            {
                return false;
            }

            var size = (ulong)length;
            if (_bufferCache is not null && _bufferCache.MayHaveGpuDirtyPages(address, size) && _bufferCache.HasGpuDirtyPages(address, size) &&
                _bufferCache.TryWriteKernelBytesToGpuOnly(address, data.AsSpan(0, length)))
            {
                if (pooled)
                {
                    StoreBufferPool.Shared.Return(data);
                }

                ShaderPipelineCache.KernelWritesOverGpu.Increment();
                ShaderPipelineCache.KernelWriteBytesOverGpu.Add(length);
                return true;
            }

            var effectiveQueue = queueId >= 0 ? queueId : 0;
            var entry = _guestPublications.AddWrite(effectiveQueue, address, size, data, length, pooled, sequence, preVisibleToWorkers: true);
            RecordDeferredKernelWrite(entry, data, length, pooled);
            return true;
        }

        // On the render thread at the store's stream position: a store into GPU-dirty pages lands on both copies.
        internal bool TryApplyKernelWriteOverGpuBytes(ulong address, ReadOnlySpan<byte> data)
        {
            var size = (ulong)data.Length;
            if (_bufferCache is null || !_bufferCache.MayHaveGpuDirtyPages(address, size) || !_bufferCache.HasGpuDirtyPages(address, size) ||
                !_bufferCache.TryWriteOverGpuBytes(address, data))
            {
                ShaderPipelineCache.KernelWritesToCpu.Increment();
                return false;
            }

            ShaderPipelineCache.KernelWritesOverGpu.Increment();
            ShaderPipelineCache.KernelWriteBytesOverGpu.Add(data.Length);
            return true;
        }
    }
}
