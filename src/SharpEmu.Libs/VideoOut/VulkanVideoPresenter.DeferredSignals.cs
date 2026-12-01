// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections.Concurrent;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private ConcurrentDictionary<ulong, PendingGuestPublications.Entry>? _flipPublications;
        private PendingGuestPublications.Entry? _capturePublication;
        private int _partialLabelReadBlocked;
        private SignalBatch? _signalBatch;

        // Consecutive labels and signals of one queue with the same tick publish as one scheduler entry.
        // Each keeps its own publish step, in order, so checks, failures, and wakes stay per entry.
        private sealed class SignalBatch(int queue)
        {
            public readonly int Queue = queue;
            public readonly List<Action> Publications = new();
            public ulong Tick;
            public ulong Sequence;
            public bool Closed;

            public bool TryAdd(Action publication)
            {
                lock (Publications)
                {
                    if (Closed) return false;
                    Publications.Add(publication);
                    return true;
                }
            }

            public void Publish()
            {
                lock (Publications) Closed = true;
                foreach (var publication in Publications) publication();
            }
        }
        public bool HasPendingMemoryPublication(ulong address, ulong size) => _guestPublications.HasLabelOverlap(address, size);

        public bool TryReadDeferredLabel(int queueId, ulong address, ulong size, out bool deferred, out ulong value)
        {
            SettleFlipDecision(-1, address, size);
            deferred = false;
            value = 0;
            if (size is not (4 or 8)) return !HasPendingMemoryPublication(address, size);
            Span<byte> bytes = stackalloc byte[(int)size];
            if (!_guestPublications.TryOverlayLabels(queueId, address, bytes, out var covered, out var newestForeign))
            {
                return false;
            }
            if (covered == 0) return true;
            if (covered != (1 << (int)size) - 1)
            {
                // Bytes outside the labels are current; GPU-written bytes need the render thread.
                Span<byte> current = stackalloc byte[(int)size];
                if (OnCommandThread) _commandThread!.WaitForPendingRange(address, size);
                if (!OnCommandThread || _bufferCache.MayHaveGpuDirtyPages(address, size) ||
                    !_commandThread!.ReadOverlay(address, current))
                {
                    Volatile.Write(ref _partialLabelReadBlocked, 1);
                    return false;
                }
                for (var index = 0; index < (int)size; index++)
                    if ((covered & (1 << index)) == 0) bytes[index] = current[index];
            }
            deferred = true;
            value = size == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (newestForeign is not null)
            {
                KeepOrderAfterForeignLabel(queueId, newestForeign.Ordinal);
                var windows = _crossQueueWindows ??= new();
                if (!windows.TryGetValue(queueId, out var current) || current.Completed || current.Ordinal < newestForeign.Ordinal)
                    windows[queueId] = newestForeign;
            }
            return true;
        }

        // The newest foreign label each queue passed a wait on; its writes follow that label until it publishes.
        // Accessed on the command thread only.
        private Dictionary<int, PendingGuestPublications.Entry>? _crossQueueWindows;

        private bool InCrossQueueOrderWindow(int queueId) =>
            _crossQueueWindows is { } windows && windows.TryGetValue(queueId, out var entry) && !entry.Completed;

        private bool InAnyCrossQueueOrderWindow()
        {
            if (_crossQueueWindows is not { } windows)
            {
                return false;
            }

            foreach (var entry in windows.Values)
            {
                if (!entry.Completed)
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasPendingOrderDependency(int queueId) =>
            InCrossQueueOrderWindow(queueId) || _guestPublications.HasQueue(queueId);

        // Test hook: runs between MustHoldForCrossQueueOrder's window check and its wake arm.
        internal Action? CrossQueueHoldCheckedForTest;

        public bool MustHoldForCrossQueueOrder(int queueId)
        {
            SettleFlipDecision(queueId);
            if (!HasPendingOrderDependency(queueId)) return false;
            CrossQueueHoldCheckedForTest?.Invoke();
            // A pending publication on this queue or a foreign label it passed must publish first and wake
            // this suspended queue. Check again after arming: a publication that completed before the arm
            // saw no armed wake, so holding then would never be woken.
            Volatile.Write(ref _partialLabelReadBlocked, 1);
            return HasPendingOrderDependency(queueId);
        }

        private const int MaxPendingPublications = 4096;

        // Collect completed GPU ticks first; only if the backlog stays full, wait on the oldest registered tick
        // instead of calling Finish() (which would flush and drain the currently open command buffer).
        private void DrainPublicationBacklog()
        {
            if (_guestPublications.Count < MaxPendingPublications) return;
            Action drain = () =>
            {
                _scheduler.RunCompletedOperations();
                if (_guestPublications.Count < MaxPendingPublications) return;
                var oldest = _guestPublications.OldestRegisteredTick();
                if (oldest != 0)
                {
                    _scheduler.Wait(oldest);
                    _scheduler.RunCompletedOperations();
                }
                else
                {
                    _scheduler.Finish();
                }
            };
            if (OnCommandThread) _commandThread!.Run(drain, nameof(DrainPublicationBacklog));
            else drain();
        }

        public bool TryDeferOrderedWrite(int queueId, ulong address, ReadOnlySpan<byte> source)
        {
            if (source.IsEmpty) return false;
            if (!HasPendingOrderDependency(queueId)) return false;
            DrainPublicationBacklog();
            if (!HasPendingOrderDependency(queueId)) return false;
            var payload = source.ToArray();
            var sequence = OnCommandThread ? _commandThread!.CurrentSequence + 1 : long.MinValue;
            var entry = _guestPublications.AddWrite(queueId, address, (ulong)source.Length, payload, payload.Length,
                pooledPayload: false, streamSequence: sequence, preVisibleToWorkers: OnCommandThread);
            try
            {
                if (OnCommandThread) _commandThread!.PostBetweenSegments(() => RecordDeferredWrite(entry, payload));
                else RecordDeferredWrite(entry, payload);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
            return true;
        }

        // Queued after earlier publications of this queue (and any ordering entry after a foreign label),
        // so the scheduler publishes it strictly in stream order.
        private void RecordDeferredWrite(PendingGuestPublications.Entry entry, byte[] payload) =>
            RecordDeferredWriteCore(entry, payload, payload.Length, pooled: false, kernel: false);

        private void RecordDeferredKernelWrite(PendingGuestPublications.Entry entry, byte[] payload, int length, bool pooled) =>
            RecordDeferredWriteCore(entry, payload, length, pooled, kernel: true);

        private void RecordDeferredWriteCore(PendingGuestPublications.Entry entry, byte[] payload, int length, bool pooled, bool kernel)
        {
            try
            {
                var dependency = _guestPublications.PredecessorTick(entry);
                Action publication = () =>
                {
                    try
                    {
                        PublishGuestEntry(entry, () =>
                        {
                            if (entry.SupersededByGpu) return;
                            var span = payload.AsSpan(0, length);
                            if (kernel && TryApplyKernelWriteOverGpuBytes(entry.Address, span)) return;
                            if (!_guestMemory.TryWrite(entry.Address, span))
                                throw SubmissionScheduler.Fatal($"Cannot publish a held-back command write: address=0x{entry.Address:X16}.");
                        });
                    }
                    finally
                    {
                        if (pooled) StoreBufferPool.Shared.Return(payload);
                    }
                };
                ulong tick;
                if (_signalBatch is { } open && open.Queue == entry.Queue &&
                    _scheduler.IsLastQueuedPublication(open.Sequence, dependency, open.Tick) && open.TryAdd(publication))
                    tick = open.Tick;
                else
                {
                    var batch = new SignalBatch(entry.Queue);
                    batch.Publications.Add(publication);
                    tick = _scheduler.QueueMemoryPublication(batch.Publish, dependency, out batch.Sequence);
                    batch.Tick = tick;
                    _signalBatch = batch;
                }
                _guestPublications.Register(entry, tick);
                if (tick == _scheduler.CurrentTick) EnsureBatchedGuestCommands();
                if (_scheduler.IsTickKnownComplete(tick)) _scheduler.RunCompletedOperations();
            }
            catch (Exception exception)
            {
                if (pooled) StoreBufferPool.Shared.Return(payload);
                FailGuestPublications(exception);
                throw;
            }
        }

        // On hardware a wait on another queue's label passes only after that label lands, so this
        // queue's later signals must not publish first. An ordering entry holds them behind it.
        private void KeepOrderAfterForeignLabel(int queueId, long foreignOrdinal)
        {
            // An older pending entry of this queue can publish before the foreign label, so it is not enough.
            if (_guestPublications.QueueFollows(queueId, foreignOrdinal)) return;
            var entry = _guestPublications.AddOrdering(queueId);
            try
            {
                if (OnCommandThread) _commandThread!.PostBetweenSegments(() => RecordOrderingEntry(entry));
                else RecordOrderingEntry(entry);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
        }

        // The scheduler publishes in queue order, so this entry completes after every earlier publication.
        private void RecordOrderingEntry(PendingGuestPublications.Entry entry)
        {
            try
            {
                var tick = _scheduler.QueueMemoryPublication(
                    () => PublishDeferredSignal(entry, false, static () => { }), _guestPublications.PredecessorTick(entry));
                _guestPublications.Register(entry, tick);
                if (tick == _scheduler.CurrentTick) EnsureBatchedGuestCommands();
                if (_scheduler.IsTickKnownComplete(tick)) _scheduler.RunCompletedOperations();
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
        }

        private static bool IsDeferredEndOfPipeSignal(EndOfPipeWriteKind kind) =>
            kind is EndOfPipeWriteKind.InterruptOnly or EndOfPipeWriteKind.Interrupt32 or
                EndOfPipeWriteKind.Interrupt64 or EndOfPipeWriteKind.InterruptWriteBack32 or
                EndOfPipeWriteKind.InterruptWriteBack64 or EndOfPipeWriteKind.Flip or
                EndOfPipeWriteKind.FlipWithWrite32 or EndOfPipeWriteKind.FlipWithInterruptWriteBack32;

        private static readonly bool DeferClockWrites = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_VIRTUAL_GPU_CLOCK"), "0", StringComparison.Ordinal);

        public bool TryDeferEndOfPipe(int queueId, in EndOfPipeWrite write)
        {
            var requireCompletion = write.WaitForGpu || (write.SamplesClockAtCompletion && DeferClockWrites);
            var hasSignal = IsDeferredEndOfPipeSignal(write.Kind);
            if (!requireCompletion && hasSignal && !HasPendingEntryAfterFlip(queueId))
                SettleFlipDecision(queueId);
            var size = write.Kind switch
            {
                EndOfPipeWriteKind.InterruptOnly or EndOfPipeWriteKind.Flip => 0UL,
                EndOfPipeWriteKind.Write32 or EndOfPipeWriteKind.WriteBack32 or EndOfPipeWriteKind.Interrupt32 or
                    EndOfPipeWriteKind.InterruptWriteBack32 or EndOfPipeWriteKind.FlipWithWrite32 or
                    EndOfPipeWriteKind.FlipWithInterruptWriteBack32 => 4UL,
                EndOfPipeWriteKind.Write64 or EndOfPipeWriteKind.WriteBack64 or EndOfPipeWriteKind.Interrupt64 or
                    EndOfPipeWriteKind.InterruptWriteBack64 or EndOfPipeWriteKind.ClockWrite or
                    EndOfPipeWriteKind.ClockWriteBack => 8UL,
                _ => throw SubmissionScheduler.Fatal("The deferred end-of-pipe kind is not supported."),
            };
            if (size != 0 && write.Destination == 0)
                throw SubmissionScheduler.Fatal("Cannot defer a label at address zero.");
            DrainPublicationBacklog();
            // A clock is only right once the GPU reached it, so even an idle queue defers it.
            var entry = _guestPublications.AddAfterPending(queueId, write.Destination, size, write.Value, requireCompletion);
            if (entry is null) return false;
            var captured = write;
            try
            {
                if (OnCommandThread)
                {
                    Action record = () => RecordDeferredSignal(entry, captured);
                    if (captured.Landing is null && !hasSignal)
                        _commandThread!.PostBetweenSegments(record);
                    else
                        _commandThread!.Post(record);
                }
                else RecordDeferredSignal(entry, captured);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
            return true;
        }

        // The stamp taken at the event's place in the stream when there was room, else the busy time at the end of
        // the submission that holds it.
        private static ulong ResolveGpuClock(VirtualGpuClock.StampHandle? stamp, ulong dependency)
        {
            if (VirtualGpuClock.Active is not { } clock)
                return EndOfPipe.ReadReferenceClock();
            if (stamp is { } handle && clock.ValueAt(handle) is { } value)
                return value;
            return clock.ValueAt(dependency);
        }

        private void RecordDeferredSignal(PendingGuestPublications.Entry entry, EndOfPipeWrite write)
        {
            try
            {
                using var completionScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandEndOfPipe);
                var hasSignal = write.Kind is EndOfPipeWriteKind.InterruptOnly or EndOfPipeWriteKind.Interrupt32 or
                    EndOfPipeWriteKind.Interrupt64 or EndOfPipeWriteKind.InterruptWriteBack32 or
                    EndOfPipeWriteKind.InterruptWriteBack64 or EndOfPipeWriteKind.Flip or
                    EndOfPipeWriteKind.FlipWithWrite32 or EndOfPipeWriteKind.FlipWithInterruptWriteBack32;
                _ = CurrentRecording();
                var dependency = _guestPublications.PredecessorTick(entry);
                // Like a signal, a clock event belongs to the tick that holds the work before it.
                var samplesClock = write.SamplesClockAtCompletion;
                if (hasSignal || write.WaitForGpu || samplesClock)
                {
                    EnsureBatchedGuestCommands();
                    dependency = _scheduler.CurrentTick;
                }
                // The stamp goes into the buffer that the tick submits, at this event's place in the stream. The state
                // handle neither flushes nor defers a barrier.
                VirtualGpuClock.StampHandle? clockStamp = null;
                if (samplesClock && VirtualGpuClock.Active is { } clock)
                    clockStamp = clock.Stamp(new Silk.NET.Vulkan.CommandBuffer(_scheduler.Current.StateHandle));
                var isFlip = write.FlipRequestId != 0;
                Action publication = () => PublishDeferredSignal(entry, isFlip, () =>
                {
                    try
                    {
                        if (entry.Size != 0)
                        {
                            Span<byte> bytes = stackalloc byte[8];
                            // The hardware samples the clock when the end-of-pipe event fires, after the
                            // earlier work finished. The value read with the packet is far too early.
                            BinaryPrimitives.WriteUInt64LittleEndian(bytes, samplesClock ? ResolveGpuClock(clockStamp, dependency) : write.Value);
                            if (!_guestMemory.TryWrite(write.Destination, bytes[..(int)entry.Size]))
                                throw SubmissionScheduler.Fatal("Cannot publish a deferred end-of-pipe label.");
                        }
                        if (hasSignal) _endOfPipe.CompleteDeferred(in write);
                        if (write.FlipRequestId != 0)
                        {
                            if (write.FlipIndex == -1) VideoOutExports.ReleaseNoBufferFlip(-1, write.FlipRequestId);
                            if (_flipPublications?.TryRemove(write.FlipRequestId, out var capture) == true && capture != entry)
                                _guestPublications.Publish(capture, static () => { });
                        }
                    }
                    catch
                    {
                        if (write.FlipRequestId != 0) VideoOutExports.CancelFlip(write.FlipRequestId);
                        throw;
                    }
                });
                ulong tick;
                if (!isFlip && _signalBatch is { } open && open.Queue == entry.Queue &&
                    _scheduler.IsLastQueuedPublication(open.Sequence, dependency, open.Tick) && open.TryAdd(publication))
                    tick = open.Tick;
                else if (isFlip)
                {
                    _signalBatch = null;
                    tick = _scheduler.QueueMemoryPublication(publication, dependency);
                }
                else
                {
                    var batch = new SignalBatch(entry.Queue);
                    batch.Publications.Add(publication);
                    tick = _scheduler.QueueMemoryPublication(batch.Publish, dependency, out batch.Sequence);
                    batch.Tick = tick;
                    _signalBatch = batch;
                }
                _guestPublications.Register(entry, tick);
                if (tick == _scheduler.CurrentTick) EnsureBatchedGuestCommands();
                // A device query per label is costly; the render loop runs later completions.
                if (_scheduler.IsTickKnownComplete(tick)) _scheduler.RunCompletedOperations();
            }
            catch (Exception exception)
            {
                if (write.FlipRequestId != 0) VideoOutExports.CancelFlip(write.FlipRequestId);
                FailGuestPublications(exception);
                throw;
            }
        }

        private void PublishGuestEntry(PendingGuestPublications.Entry entry, Action write)
        {
            try { _guestPublications.Publish(entry, write); }
            catch (Exception exception) { FailGuestPublications(exception); throw; }
            finally { WakePublicationConsumers(); }
        }

        // The command processor already sees deferred label values, so most label publications wake nobody.
        private void PublishDeferredSignal(PendingGuestPublications.Entry entry, bool isFlip, Action write)
        {
            try { _guestPublications.Publish(entry, write); }
            catch (Exception exception) { FailGuestPublications(exception); throw; }
            if (isFlip || Interlocked.Exchange(ref _partialLabelReadBlocked, 0) != 0 || !_guestPublications.HasQueue(entry.Queue))
                WakePublicationConsumers();
        }

        private void FailGuestPublications(Exception exception)
        {
            _guestPublications.Fail(exception);
            HashSet<ulong>? uncaptured;
            lock (_gate)
            {
                _flipCaptureFailure ??= exception;
                uncaptured = _uncapturedGpuFlips;
                _uncapturedGpuFlips = null;
            }
            if (uncaptured is not null)
                foreach (var request in uncaptured) VideoOutExports.CancelFlip(request);
            if (_flipPublications is { } flips)
                foreach (var request in flips.Keys)
                    if (flips.TryRemove(request, out _)) VideoOutExports.CancelFlip(request);
            WakePublicationConsumers();
        }

        private void WakePublicationConsumers()
        {
            _commandStream?.NotifyPublicationCompleted();
            WakeRenderThread();
        }
    }
}
