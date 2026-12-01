// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.VideoOut;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Scheduling;

[Collection(SchedulingStateCollection.Name)]
public sealed class PendingGuestPublicationTests
{
    [Fact]
    public void PlainBufferReadTracksLateGpuOverlaysAndPropagatesPublicationFailure()
    {
        var publications = new PendingGuestPublications();
        const ulong address = 0x10000;
        var label = publications.AddAfterPending(1, address, 4, 1, requireCompletion: true)!;
        Assert.True(publications.TryGetClearReadSnapshot(address, 16, out var snapshot));
        Assert.False(publications.MayNeedNewOverlay(snapshot));
        var disjoint = publications.Add(1, address + 16, 8);
        Assert.True(publications.TryGetClearReadSnapshot(address, 16, out snapshot));
        var dump = publications.Add(1, address, 4);
        dump.GpuSlot = 3;
        Assert.True(publications.MayNeedNewOverlay(snapshot));
        Assert.False(publications.TryGetClearReadSnapshot(address, 16, out _));
        publications.Publish(dump, static () => { });
        publications.Publish(disjoint, static () => { });
        Assert.False(publications.MayNeedNewOverlay(snapshot));
        publications.Publish(label, static () => { });
        publications.Fail(new InvalidOperationException("Device lost."));
        Assert.False(publications.TryGetClearReadSnapshot(address, 16, out _));
        Assert.Throws<InvalidOperationException>(() => publications.OverlapTick(address, 16, includeLabels: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeferredCompletionReadsPublishedCountWithoutStoppingPackets(bool flip)
    {
        for (var iteration = 0; iteration < 16; iteration++)
        {
            using var harness = new DeferredSignalHarness();
            var runner = harness.Runner;
            harness.AddDump();
            harness.Scheduler.Flush();
            var packet = flip
                ? StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.Flip, 1, 0, 0, 0, 0)
                : StreamRunner.Packet(PacketOpcode.ReleaseMemory, 0x528, 2u << 24, 0, 0, 0, 0, 0);
            Assert.Equal(SubmissionProgress.Complete, runner.Run(packet));
            Assert.Empty(harness.Observed);
            harness.Scheduler.Flush();
            harness.Device.Complete(2);
            harness.Scheduler.RunCompletedOperations();
            Assert.Equal([(1UL << 63) | 37], harness.Observed);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DelayedDumpHoldsLabelsInterruptsAndFlipsBeforeTheirStores(int kind)
    {
        for (var iteration = 0; iteration < 16; iteration++)
        {
            using var harness = new DeferredSignalHarness();
            var runner = harness.Runner;
            harness.AddDump();
            harness.Scheduler.Flush();
            var label = StreamRunner.LabelAddress;
            var packet = kind switch
            {
                2 => StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.Flip, 1, 0, 0, 0, 0),
                3 => StreamRunner.CustomPacket(PacketOpcode.Nop, 0, 0x6875_0778,
                    StreamRunner.Low(label), StreamRunner.High(label), 7),
                _ => StreamRunner.Packet(PacketOpcode.ReleaseMemory, 0x528,
                    (1u << 29) | (kind == 1 ? 2u << 24 : 0),
                    StreamRunner.Low(label), StreamRunner.High(label), 7, 0, 0),
            };
            var wait = StreamRunner.Packet(PacketOpcode.WaitRegisterMemory, 0x13,
                StreamRunner.Low(label), StreamRunner.High(label), 7, uint.MaxValue, 0);
            runner.Load(kind == 2 ? [packet] : [packet, wait]);
            Assert.Equal(SubmissionProgress.Complete, runner.Run());
            Assert.Empty(runner.Host.EndOfPipeWrites);
            Assert.Equal(0u, runner.Host.ReadDword(label));
            harness.Scheduler.Flush();
            harness.Device.Complete(2);
            harness.Scheduler.RunCompletedOperations();
            Assert.Equal(kind == 2 ? 0u : 7u, runner.Host.ReadDword(label));
            Assert.Equal(0, harness.Pending.Count);
            Assert.Equal((1UL << 63) | 37, runner.Host.ReadQword(StreamRunner.DataAddress));
        }
    }

    [Fact]
    public void CommandProcessorReadsPartOfDeferredLabelButNotPendingDump()
    {
        var pending = new PendingGuestPublications();
        pending.Add(0, 0x2000, 8);
        Assert.NotNull(pending.AddAfterPending(0, 0x1000, 8, 0x1122_3344_5566_7788));
        Span<byte> bytes = stackalloc byte[4];
        Assert.True(pending.TryOverlayLabels(0x1004, bytes, out var covered));
        Assert.Equal(0xF, covered);
        Assert.Equal(0x1122_3344u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.True(pending.TryOverlayLabels(0x0FFC, bytes.ToArray(), out covered));
        Assert.Equal(0x0, covered);
        Assert.True(pending.TryOverlayLabels(0x0FFE, bytes, out covered));
        Assert.Equal(0xC, covered);
        Assert.False(pending.TryOverlayLabels(0x2004, bytes, out _));
    }

    // A held write is visible to command-processor reads at once, which keep their order after it when it belongs to
    // another queue; a CPU read (no queue) and any read over a pending dump still wait.
    [Fact]
    public void CommandProcessorReadsHeldWriteButCpuReadsWait()
    {
        var pending = new PendingGuestPublications();
        var held = pending.AddWrite(1, 0x1000, 4, [0x44, 0x33, 0x22, 0x11]);
        var bytes = new byte[4];
        Assert.True(pending.TryOverlayLabels(0, 0x1000, bytes, out var covered, out var foreign));
        Assert.Equal(0xF, covered);
        Assert.Equal(0x1122_3344u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.Same(held, foreign);
        Assert.True(pending.TryOverlayLabels(1, 0x1002, new byte[4], out covered, out foreign));
        Assert.Equal(0x3, covered);
        Assert.Null(foreign);
        Assert.False(pending.TryOverlayLabels(0x1000, new byte[4], out _));
        pending.Add(2, 0x1000, 8);
        Assert.False(pending.TryOverlayLabels(0, 0x1000, new byte[4], out _, out _));
    }

    [Fact]
    public void PageIndexFindsEntryAcrossPagesUntilPublished()
    {
        var pending = new PendingGuestPublications();
        var entry = pending.Add(0, 0x1FFC, 8);
        pending.Register(entry, 5);
        Assert.True(pending.HasOverlap(0x2000, 4));
        Assert.True(pending.HasOverlap(0x0, 0x10_0000));
        Assert.False(pending.HasOverlap(0x3000, 4));
        Assert.Equal(5UL, pending.OverlapTick(0x1000, 0x1000));
        pending.Publish(entry, static () => { });
        Assert.False(pending.HasOverlap(0x2000, 4));
        Assert.Equal(0UL, pending.OverlapTick(0x0, 0x10_0000));
    }

    [Fact]
    public void ResourceReadsWaitForDumpsButNotDeferredLabels()
    {
        var pending = new PendingGuestPublications();
        var dump = pending.Add(0, 0x2000, 8);
        pending.Register(dump, 3);
        var label = pending.AddAfterPending(0, 0x5000, 4, 7)!;
        pending.Register(label, 4);
        Assert.Equal(0UL, pending.OverlapTick(0x5000, 0x100, includeLabels: false));
        Assert.Equal(4UL, pending.OverlapTick(0x5000, 0x100));
        Assert.Equal(3UL, pending.OverlapTick(0x2000, 0x100, includeLabels: false));
        Assert.True(pending.HasOverlap(0x0, 0x10_0000, includeLabels: false));
        pending.Publish(dump, static () => { });
        Assert.False(pending.HasOverlap(0x0, 0x10_0000, includeLabels: false));
        Assert.True(pending.HasOverlap(0x0, 0x10_0000));
    }

    [Fact]
    public void OverlaidReadsSkipOnlyDumpsWithGpuSlots()
    {
        var pending = new PendingGuestPublications();
        var shadowed = pending.Add(0, 0x2000, 8);
        pending.Register(shadowed, 3);
        shadowed.GpuSlot = 0;
        var plain = pending.Add(0, 0x3000, 8);
        pending.Register(plain, 4);
        Assert.Equal(0UL, pending.OverlapTick(0x2000, 0x100, includeLabels: false, skipGpuSlots: true));
        Assert.Equal(3UL, pending.OverlapTick(0x2000, 0x100, includeLabels: false));
        Assert.Equal(4UL, pending.OverlapTick(0x2000, 0x1100, includeLabels: false, skipGpuSlots: true));
        Assert.Equal(4UL, pending.OverlapTick(0x2000, 0x1100));
        Assert.Contains(shadowed, pending.PendingDumps);
    }

    [Fact]
    public void OverlaidReadsSkipRegisteredHeldWriteWithPayloadAndDeferUnregisteredVisibility()
    {
        var pending = new PendingGuestPublications();
        var held = pending.AddWrite(0, 0x2000, 4, [0x78, 0x56, 0x34, 0x12]);

        // Before the render thread registers a held write, it is not yet in PendingDumps for earlier GPU commands.
        Assert.DoesNotContain(held, pending.PendingDumps);
        Assert.True(pending.TryGetClearReadSnapshot(0x2000, 16, out _));
        // Command-processor reads still see the held write immediately.
        Assert.True(pending.HasLabelOverlap(0x2000, 4));
        Assert.True(pending.HasOverlap(0x2000, 4, includeLabels: false));

        var ordinalBeforeRegister = pending.Ordinal;
        pending.Register(held, 3);
        Assert.True(pending.Ordinal > ordinalBeforeRegister);
        Assert.Contains(held, pending.PendingDumps);
        Assert.False(pending.TryGetClearReadSnapshot(0x2000, 16, out _));

        // Overlaid GPU reads copy the known payload directly instead of stalling on the GPU tick.
        Assert.Equal(0UL, pending.OverlapTick(0x2000, 0x100, includeLabels: false, skipGpuSlots: true));
        // Non-overlaid reads still wait for the held write to land in guest memory.
        Assert.Equal(3UL, pending.OverlapTick(0x2000, 0x100, includeLabels: false, skipGpuSlots: false));

        // A held write without a known payload still waits even on overlaid reads.
        var noPayload = pending.AddWrite(0, 0x3000, 4);
        pending.Register(noPayload, 4);
        Assert.Equal(4UL, pending.OverlapTick(0x3000, 0x100, includeLabels: false, skipGpuSlots: true));
    }

    [Fact]
    public void AbsorbedWriteSkipsOnlyContainedHeldWritesAndSupersedeClearsRangeWithoutDroppingQueueOrder()
    {
        var pending = new PendingGuestPublications();
        var held = pending.AddWrite(0, 0x2010, 8, [1, 2, 3, 4, 5, 6, 7, 8]);
        pending.Register(held, 5);
        var label = pending.AddAfterPending(0, 0x4000, 4, 99)!;
        pending.Register(label, 6);

        // Contained held write with payload is skipped for AbsorbedWrite; partial overlap or deferred label still waits.
        Assert.Equal(0UL, pending.OverlapTick(0x2000, 0x100, includeLabels: true, skipContainedHeldWrites: true));
        Assert.Equal(5UL, pending.OverlapTick(0x2014, 0x100, includeLabels: true, skipContainedHeldWrites: true));
        Assert.Equal(6UL, pending.OverlapTick(0x4000, 0x100, includeLabels: true, skipContainedHeldWrites: true));
        Assert.Equal(5UL, pending.OverlapTick(0x2000, 0x100, includeLabels: true, skipContainedHeldWrites: false));

        // Superseding removes the held write from range indices/overlays while keeping queue ordering until Publish.
        var ordinalBefore = pending.Ordinal;
        Assert.True(pending.TrySupersedeHeldWrite(held));
        Assert.False(pending.TrySupersedeHeldWrite(held));
        Assert.True(pending.Ordinal > ordinalBefore);
        Assert.DoesNotContain(held, pending.PendingDumps);
        Assert.False(pending.HasOverlap(0x2000, 0x100));
        Assert.False(pending.HasLabelOverlap(0x2010, 8));
        Span<byte> forwarded = stackalloc byte[8];
        Assert.True(pending.TryOverlayLabels(1, 0x2010, forwarded, out var covered, out _));
        Assert.Equal(0, covered);
        Assert.True(pending.HasQueue(0));

        // Publishing both entries drains the queue cleanly without double-deindexing.
        pending.Publish(held, static () => { });
        Assert.True(pending.HasQueue(0));
        pending.Publish(label, static () => { });
        Assert.False(pending.HasQueue(0));
        Assert.Equal(0, pending.Count);
    }

    [Fact]
    public void TryOverlayHeldWritesRespectsSequenceOrderAndRejectsNonHeldOverlap()
    {
        var pending = new PendingGuestPublications();
        var first = pending.AddWrite(0, 0x2000, 8, [1, 2, 3, 4, 5, 6, 7, 8], streamSequence: 10);
        pending.Register(first, 1);
        var second = pending.AddWrite(0, 0x2004, 4, [0xAA, 0xBB, 0xCC, 0xDD], streamSequence: 20);
        pending.Register(second, 1);

        // Before sequence 15: only first write applies.
        var dst = new byte[8];
        Assert.True(pending.TryOverlayHeldWrites(0x2000, dst, beforeSequence: 15, out var overlaid, PendingGuestPublications.UnregisteredHeldWritePolicy.Reject));
        Assert.True(overlaid);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, dst);

        // Before sequence 25: second overwrites the upper 4 bytes in FIFO order.
        Array.Clear(dst);
        Assert.True(pending.TryOverlayHeldWrites(0x2000, dst, beforeSequence: 25, out overlaid, PendingGuestPublications.UnregisteredHeldWritePolicy.Reject));
        Assert.True(overlaid);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 0xAA, 0xBB, 0xCC, 0xDD }, dst);

        // Unregistered held write is rejected under Reject, ignored under Ignore (render thread), and included under Include.
        var future = pending.AddWrite(0, 0x2000, 4, [9, 9, 9, 9], streamSequence: 30);
        Assert.False(pending.TryOverlayHeldWrites(0x2000, dst, beforeSequence: 40, out _, PendingGuestPublications.UnregisteredHeldWritePolicy.Reject));
        Array.Clear(dst);
        Assert.True(pending.TryOverlayHeldWrites(0x2000, dst, beforeSequence: 40, out overlaid, PendingGuestPublications.UnregisteredHeldWritePolicy.Ignore));
        Assert.True(overlaid);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 0xAA, 0xBB, 0xCC, 0xDD }, dst);
        Assert.True(pending.TryOverlayHeldWrites(0x2000, dst, beforeSequence: 25, out _, PendingGuestPublications.UnregisteredHeldWritePolicy.Reject));
        pending.Register(future, 2);

        // A deferred label over the same range is not overlayable by TryOverlayHeldWrites.
        Assert.False(pending.HasNonHeldWriteOverlap(0x2000, 8));
        _ = pending.AddAfterPending(0, 0x2000, 4, 0x12345678);
        Assert.True(pending.HasNonHeldWriteOverlap(0x2000, 8));
        Assert.False(pending.TryOverlayHeldWrites(0x2000, dst, beforeSequence: long.MaxValue, out _, PendingGuestPublications.UnregisteredHeldWritePolicy.Include));
    }

    [Fact]
    public void WorkerReadOrdinalAndFilterIgnorePreVisibleHeldWritesAndTrackNonHeldPages()
    {
        var pending = new PendingGuestPublications();
        Assert.False(pending.MayHaveEverInvalidatedWorkerRead(0x10000, 8));

        // Command-thread pre-visible held writes must not bump WorkerReadOrdinal or saturate the worker-read page filter.
        var ordinalBefore = pending.WorkerReadOrdinal;
        var preVisible = pending.AddWrite(0, 0x30000, 0x4000, new byte[0x4000], streamSequence: 5, preVisibleToWorkers: true);
        pending.Register(preVisible, 1);
        Assert.Equal(ordinalBefore, pending.WorkerReadOrdinal);
        Assert.False(pending.MayHaveEverInvalidatedWorkerRead(0x30000, 0x4000));
        Assert.False(pending.HasNonHeldWriteOverlap(0x30000, 0x4000));
        pending.Publish(preVisible, static () => { });
        Assert.Equal(ordinalBefore, pending.WorkerReadOrdinal);
        Assert.False(pending.MayHaveEverInvalidatedWorkerRead(0x30000, 0x4000));

        // Non-held publications (and non-preVisible writes) bump WorkerReadOrdinal and mark the sticky page filter.
        var nonHeld = pending.Add(0, 0x10000, 8);
        pending.Register(nonHeld, 2);
        Assert.True(pending.WorkerReadOrdinal > ordinalBefore);
        Assert.True(pending.HasNonHeldWriteOverlap(0x10000, 8));
        Assert.True(pending.MayHaveEverInvalidatedWorkerRead(0x10000, 8));
        Assert.False(pending.MayHaveEverInvalidatedWorkerRead(0x20000, 8));
        pending.Publish(nonHeld, static () => { });
        Assert.False(pending.HasNonHeldWriteOverlap(0x10000, 8));
        Assert.True(pending.MayHaveEverInvalidatedWorkerRead(0x10000, 8));
        Assert.False(pending.MayHaveEverInvalidatedWorkerRead(0x20000, 8));
    }

    [Fact]
    public void OtherQueueLabelsStayImmediate()
    {
        var runner = new StreamRunner(1);
        var pending = new PendingGuestPublications();
        pending.Add(0, StreamRunner.DataAddress, 8);
        runner.Host.PendingPublications = pending.HasQueue;
        var label = StreamRunner.LabelAddress;
        Assert.Equal(SubmissionProgress.Complete, runner.Run(StreamRunner.Packet(PacketOpcode.ReleaseMemory,
            0x528, 1u << 29, StreamRunner.Low(label), StreamRunner.High(label), 7, 0, 0)));
        Assert.Equal(7u, runner.Host.ReadDword(label));
    }

    [Fact]
    public void PublicationUsesItsRegisteredTickAndRunsOutsideCallbackScope()
    {
        var device = new FakeTickDevice();
        using var scheduler = NewActiveScheduler(device);
        var pending = new PendingGuestPublications();
        var entry = pending.Add(0, 0x1000, 8);
        pending.Register(entry, scheduler.CurrentTick);
        var result = 0;
        scheduler.QueueCompletionAction(() => result = 37);
        scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
        {
            Assert.False(SubmissionScheduler.InDeferredOperation);
            Assert.Equal(37, result);
        }));
        scheduler.Flush();
        scheduler.RunCompletedOperations();
        Assert.True(pending.HasQueue(0));
        device.Complete(1);
        scheduler.RunCompletedOperations();
        Assert.False(pending.HasQueue(0));
        Assert.Equal(2UL, scheduler.CurrentTick);
        device.CompleteOnSubmit = true;
    }

    [Fact]
    public void ReentrantCollectionDoesNotPublishLaterWritesFirst()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var order = new List<int>();
        scheduler.QueueMemoryPublication(() =>
        {
            scheduler.RunCompletedOperations();
            order.Add(1);
        });
        scheduler.QueueMemoryPublication(() => order.Add(2));
        scheduler.Flush();
        scheduler.RunCompletedOperations();
        Assert.Equal([1, 2], order);
    }

    [Fact]
    public void MappingDrainIncludesPublicationAndAllowsRequiredMemoryDrain()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var published = false;
        scheduler.QueueMemoryPublication(() =>
        {
            Assert.False(scheduler.InsideTickCallback);
            scheduler.FinishMemoryAccess();
            published = true;
        });
        scheduler.FinishMemoryAccess();
        Assert.True(published);
    }

    [Fact]
    public void LaterOverlappingStoreRunsAfterPublication()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var pending = new PendingGuestPublications();
        var entry = pending.Add(0, 0x1000, 8);
        pending.Register(entry, scheduler.CurrentTick);
        ulong value = 0;
        scheduler.QueueMemoryPublication(() => pending.Publish(entry, () => value = (1UL << 63) | 37));
        scheduler.Flush();
        scheduler.Wait(pending.OverlapTick(0x1000, 8));
        scheduler.RunCompletedOperations();
        Assert.Equal((1UL << 63) | 37, value);
        value = 5;
        scheduler.RunCompletedOperations();
        Assert.Equal(5UL, value);
        Assert.Equal(0, pending.Count);
    }

    [Fact]
    public void OverlapTracksOnlyRecordedWorkAndFailureClearsPendingEntries()
    {
        var pending = new PendingGuestPublications();
        var entry = pending.Add(0, 0x1000, 8);
        Assert.True(pending.HasOverlap(0x1004, 8));
        Assert.False(pending.HasOverlap(0x1008, 8));
        Assert.Equal(0UL, pending.OverlapTick(0x1000, 8));
        pending.Register(entry, 3);
        Assert.Equal(3UL, pending.OverlapTick(0x1004, 8));
        Assert.Throws<IOException>(() => pending.Publish(entry, () => throw new IOException("write failed")));
        Assert.Equal(0, pending.Count);
        Assert.Throws<InvalidOperationException>(() => pending.HasQueue(0));
    }
}
