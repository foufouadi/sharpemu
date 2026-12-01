// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

using SharpEmu.Libs.Gpu.GpuCommands;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private readonly PendingGuestPublications _guestPublications = new();

        public bool HasPendingPublications(int queueId)
        {
            SettleFlipDecision(queueId);
            return _guestPublications.HasQueue(queueId);
        }

        private static readonly bool OcclusionGpuDumps = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_OCCLUSION_GPU_DUMPS"), "0", StringComparison.Ordinal);

        internal VulkanOcclusionQueries OcclusionQueries()
        {
            if (_occlusionQueries is { } existing) return existing;
            var queries = new VulkanOcclusionQueries(_vk, _device);
            try { if (OcclusionGpuDumps && _deviceInfo is not null) queries.EnableGpuResults(_deviceInfo, _scheduler); }
            catch { queries.Dispose(); throw; }
            return _occlusionQueries = queries;
        }

        internal bool HasOverlappingPublications(ulong address, ulong size, bool includeLabels, bool skipGpuSlots = false,
            bool skipContainedHeldWrites = false, bool includeUnregistered = true) =>
            _guestPublications.HasOverlap(address, size, includeLabels, skipGpuSlots, skipContainedHeldWrites, includeUnregistered);

        internal void CompleteOverlappingPublications(ulong address, ulong size, bool includeLabels = true, bool skipGpuSlots = false,
            bool skipContainedHeldWrites = false)
        {
            if (OnCommandThread)
            {
                if (!_guestPublications.HasOverlap(address, size, includeLabels, skipGpuSlots, skipContainedHeldWrites)) return;
                CompletePublicationsOnRenderThread(address, size, includeLabels, skipGpuSlots, skipContainedHeldWrites);
                return;
            }
            var tick = _guestPublications.OverlapTick(address, size, includeLabels, skipGpuSlots, skipContainedHeldWrites);
            if (tick == 0) return;
            _scheduler.Wait(tick);
            _scheduler.RunCompletedOperations();
        }

        private void CompletePublicationsOnRenderThread(ulong address, ulong size, bool includeLabels, bool skipGpuSlots,
            bool skipContainedHeldWrites) =>
            _commandThread!.Run(() => CompleteOverlappingPublications(address, size, includeLabels, skipGpuSlots, skipContainedHeldWrites),
                nameof(CompleteOverlappingPublications));

        public bool TryReadOcclusionCounter(int queueId, out ulong value)
        {
            if (OnCommandThread)
            {
                var result = _commandThread!.Run(() =>
                {
                    var supported = TryReadOcclusionCounter(queueId, out var count);
                    return (Supported: supported, Count: count);
                });
                value = result.Count;
                return result.Supported;
            }

            value = 0;
            if (!_supportsPreciseOcclusion) return false;

            // Complete earlier GPU writes before the interpreter publishes the ready bit.
            FlushAndWait();
            value = OcclusionQueries().Read(queueId);
            return true;
        }

        public bool ResetOcclusionCounter(int queueId)
        {
            if (!_supportsPreciseOcclusion) return false;
            if (OnCommandThread)
            {
                _commandThread!.Post(() => ResetOcclusionCounter(queueId));
                return true;
            }

            _recording?.EndRendering();
            var queries = OcclusionQueries();
            if (queries.HasGpuResults) EnsureBatchedGuestCommands();
            queries.Reset(queueId);
            return true;
        }

        public bool DumpOcclusionCounter(int queueId, ulong address, uint instanceMask, uint strideBytes)
        {
            if (!_supportsPreciseOcclusion) return false;
            if (instanceMask == 0) return true;
            DrainPublicationBacklog();
            var size = (ulong)System.Numerics.BitOperations.Log2(instanceMask) * strideBytes + sizeof(ulong);
            var publication = _guestPublications.Add(queueId, address, size);
            try
            {
                if (OnCommandThread)
                    _commandThread!.Post(() => RecordOcclusionDump(publication, address, instanceMask, strideBytes));
                else
                    RecordOcclusionDump(publication, address, instanceMask, strideBytes);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
            return true;
        }

        private void RecordOcclusionDump(PendingGuestPublications.Entry publication, ulong address,
            uint instanceMask, uint strideBytes)
        {
            try
            {
                _recording?.EndRendering();
                var queries = OcclusionQueries();
                _ = CurrentRecording();
                if (queries.HasGpuResults)
                {
                    EnsureBatchedGuestCommands();
                    publication.DumpMask = instanceMask;
                    publication.DumpStride = strideBytes;
                    publication.GpuSlot = (long)queries.RecordGpuDump(publication.Queue);
                }
                ulong result = 0;
                var ready = false;
                queries.Dump(publication.Queue, count => { result = count; ready = true; });
                var needsSubmit = !ready && queries.HasUnsubmitted;
                if (needsSubmit)
                {
                    EnsureBatchedGuestCommands();
                    queries.Submit(_scheduler);
                }
                // Ready results also enter the FIFO so a reset cannot overtake an older dump.
                var tick = _scheduler.QueueMemoryPublication(() => PublishGuestEntry(publication, () =>
                {
                    if (!ready) throw SubmissionScheduler.Fatal("The occlusion result is not complete.");
                    PublishOcclusionDump(address, instanceMask, strideBytes, result);
                }), ready ? 0 : queries.SubmittedTick(publication.Queue));
                _guestPublications.Register(publication, tick);
                // The slice and render-loop flushes submit the open batch, and a CPU wait submits its tick.
                // A flush here would split the slice into two submissions.
                if (needsSubmit || tick == _scheduler.CurrentTick) EnsureBatchedGuestCommands();
                if (_scheduler.IsTickKnownComplete(tick)) _scheduler.RunCompletedOperations();
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
        }

        private void PublishOcclusionDump(ulong address, uint instanceMask, uint strideBytes, ulong count)
        {
            const ulong readyBit = 1UL << 63;
            Span<byte> bytes = stackalloc byte[sizeof(ulong)];
            for (var block = 0; block < 24; block++)
            {
                if ((instanceMask & (1u << block)) == 0) continue;
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, block == 0 ? readyBit | (count & (readyBit - 1)) : readyBit);
                var destination = address + (ulong)block * strideBytes;
                if (!_guestMemory.TryWrite(destination, bytes))
                    throw SubmissionScheduler.Fatal($"Cannot publish an occlusion result: address=0x{destination:X16}.");
            }
        }

        // A GPU read after a dump or held command write gets the newer value in stream order; guest memory gets it later.
        private void OverlayPendingDumps(GpuBuffer target, ulong targetOffset, ulong address, ulong size)
        {
            var dumps = _guestPublications.PendingDumps;
            if (dumps.Length == 0 || !_guestPublications.MayOverlap(address, size)) return;
            var queries = _occlusionQueries is { HasGpuResults: true } active ? active : null;
            Span<BufferCopy> regions = stackalloc BufferCopy[24];
            foreach (var dump in dumps)
            {
                if (address >= dump.Address + dump.Size || dump.Address >= address + size) continue;
                if (dump.HeldWrite)
                {
                    if (!dump.Registered || dump.SupersededByGpu || dump.Payload is not { } payload) continue;
                    var persistent = target.CacheIdentifier.IsValid;
                    if (persistent && target.CpuAddress <= dump.Address &&
                        dump.Address + dump.Size <= target.CpuAddress + target.Size)
                    {
                        if (ReferenceEquals(dump.AppliedTarget, target) && dump.AppliedUploadEpoch == target.CpuUploadEpoch)
                        {
                            continue;
                        }
                        _bufferCache.WriteOverlayBytes(target, target.Offset(dump.Address), payload.AsSpan(0, dump.PayloadLength));
                        dump.AppliedTarget = target;
                        dump.AppliedUploadEpoch = target.CpuUploadEpoch;
                        continue;
                    }
                    var first = Math.Max(dump.Address, address);
                    var end = Math.Min(dump.Address + dump.Size, address + size);
                    _bufferCache.WriteOverlayBytes(target, targetOffset + (first - address),
                        payload.AsSpan((int)(first - dump.Address), (int)(end - first)));
                    continue;
                }
                if (dump.GpuSlot < 0 || queries is null) continue;
                var count = 0;
                for (var block = 0; block < 24; block++)
                {
                    if ((dump.DumpMask & (1u << block)) == 0) continue;
                    var blockAddress = dump.Address + (ulong)block * dump.DumpStride;
                    var first = Math.Max(blockAddress, address);
                    var end = Math.Min(blockAddress + sizeof(ulong), address + size);
                    if (first >= end) continue;
                    var source = (block == 0 ? (ulong)dump.GpuSlot : VulkanOcclusionQueries.ReadySlotOffset) + (first - blockAddress);
                    regions[count++] = new BufferCopy(source, targetOffset + (first - address), end - first);
                }
                if (count != 0) RecordDumpOverlay(queries.DumpValues, target, regions[..count]);
            }
        }

        // A GPU write that covers a held command write's range takes over the range in stream order: copy the held
        // write's bytes into the GPU buffer before the shader runs and skip its later host write into guest memory.
        private void AbsorbPendingHeldWrites(GpuBuffer target, ulong targetOffset, ulong address, ulong size)
        {
            var dumps = _guestPublications.PendingDumps;
            if (dumps.Length == 0 || !_guestPublications.MayOverlap(address, size)) return;
            var end = address + size;
            foreach (var dump in dumps)
            {
                if (!dump.HeldWrite || !dump.Registered || dump.SupersededByGpu || dump.Payload is not { } payload) continue;
                if (dump.Address < address || dump.Address + dump.Size > end) continue;
                _bufferCache.WriteOverlayBytes(target, targetOffset + (dump.Address - address), payload.AsSpan(0, dump.PayloadLength));
                _guestPublications.TrySupersedeHeldWrite(dump);
            }
        }

        private void RecordDumpOverlay(GpuBuffer source, GpuBuffer target, ReadOnlySpan<BufferCopy> regions)
        {
            var command = _scheduler.Current;
            command.EndRendering();
            var native = new CommandBuffer(command.Handle);
            var barrier = new MemoryBarrier2
            {
                SType = StructureType.MemoryBarrier2,
                SrcAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
                DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
            };
            VulkanSynchronization.PipelineBarrier(_vk, native, PipelineStageFlags.AllCommandsBit,
                PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null);
            fixed (BufferCopy* copies = regions)
                _vk.CmdCopyBuffer(native, source.Handle, target.Handle, (uint)regions.Length, copies);
            foreach (var region in regions) target.NoteGpuWrite(region.DstOffset, region.Size);
            VulkanSynchronization.PipelineBarrier(_vk, native, PipelineStageFlags.AllCommandsBit,
                PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null);
        }

    }

    private sealed partial class RecordingHost
    {
        private bool _occlusionCounting;
        private VulkanOcclusionQueries.Block? _workerQueryBlock;
        private bool _workerQueryActive;
        private static readonly ThreadCounter _workerQueries = new();

        internal static long TakeWorkerQueries() => _workerQueries.Take();

        private void SetOcclusionCounting(uint control)
        {
            const uint incrementDisabled = 1u;
            const uint counterZeroEnabled = 1u << 8;
            var enabled = (control & (incrementDisabled | counterZeroEnabled)) == counterZeroEnabled;
            if (enabled && _worker && _presenter._supportsPreciseOcclusion && _presenter._occlusionQueries is null)
                throw Serial("occlusion counting", resumable: true);
            if (enabled != _occlusionCounting)
                EndRendering();
            if (enabled && _presenter._supportsPreciseOcclusion)
                _ = _presenter.OcclusionQueries();
            _occlusionCounting = enabled;
        }

        private void BeginWorkerQuery(CommandBuffer command)
        {
            if (_presenter._occlusionQueries is not { } queries)
                return;
            if (_workerQueryBlock is null || VulkanOcclusionQueries.IsFull(_workerQueryBlock))
            {
                _workerQueryBlock = queries.RentBlock(command);
                (_segment!.QueryBlocks ??= []).Add(_workerQueryBlock);
            }

            queries.BeginInBlock(command, _workerQueryBlock);
            _workerQueryActive = true;
            _workerQueries.Increment();
        }

        private void EndWorkerQuery(CommandBuffer command)
        {
            if (!_workerQueryActive)
                return;
            _presenter._occlusionQueries!.EndInBlock(command, _workerQueryBlock!);
            _workerQueryActive = false;
        }

        private void TraceOcclusionDraw(uint? indexCount = null)
        {
            if (!_worker)
            {
                _presenter._occlusionQueries?.TraceDraw(indexCount);
            }
        }
    }
}
