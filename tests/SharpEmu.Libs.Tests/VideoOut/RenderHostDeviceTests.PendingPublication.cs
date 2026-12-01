// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PendingDumpPreservesDirtyNeighborAndLaterOverlappingFill(bool laterFill, bool deferredLabel)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address + 16, 4, true);
                buffer.Fill(offset, 4, 0x12345678);
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                var entry = pending.Add(0, address, 8);
                pending.Register(entry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
                {
                    Assert.False(SubmissionScheduler.InDeferredOperation);
                    presenter.InvokeMethod("PublishOcclusionDump", address, 1u, 8u, 37UL);
                }));
                harness.Scheduler.Flush();
                if (deferredLabel)
                    Assert.True(((ICommandStreamHost)presenter.Instance).TryDeferEndOfPipe(0,
                        new EndOfPipeWrite(EndOfPipeWriteKind.Write64, 1, address, 91)));
                if (laterFill)
                    harness.Cache.FillBuffer(address, 8, 0x11223344, false);
                harness.Scheduler.FinishMemoryAccess();
                Assert.Equal(0, pending.Count);
            });
            var bytes = harness.Read(address, 20);
            Assert.Equal(laterFill ? 0x1122334411223344UL : deferredLabel ? 91UL : (1UL << 63) | 37,
                BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16)));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    // A shader resource read behind a held-back command write sees the written bytes, as the command processor's
    // own reads do; it used to read memory the write had not reached yet.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResourceReadCompletesAnOverlappingHeldWrite(bool resident)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var (read, left) = presenter.Run(() =>
            {
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                var entry = pending.AddWrite(33, address + 0x40, 4);
                pending.Register(entry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
                    Assert.True(harness.Memory.TryWrite(address + 0x40, BitConverter.GetBytes(0x55667788u)))));
                harness.Scheduler.Flush();
                var host = (IShaderPipelineHost)presenter.Instance;
                uint word;
                if (resident)
                {
                    var bytes = new byte[sizeof(uint)];
                    Assert.True(host.TryReadResidentGuestBytes(address + 0x40, bytes, false));
                    word = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                }
                else
                {
                    Assert.True(host.TryReadGuestWord(address + 0x40, out word));
                }

                return (word, pending.Count);
            });
            Assert.Equal(0x55667788u, read);
            Assert.Equal(0, left);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    // A held command-processor write or a pending occlusion dump over a range lands before a shader reads it, through a
    // buffer binding or a planned device address alike.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void APendingPublicationIsVisibleToAGpuReader(bool dump, bool deviceAddress)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite) + 0x40;
        harness.Write(address, BitConverter.GetBytes(0x1111111111111111UL));
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3);
        var snapshot = new ResourceSnapshot
        {
            DeviceAddressRanges = [new DeviceAddressRange(0, address, 32, true, false)],
        };
        var expected = dump ? (1UL << 63) | 37 : 0x5566778899AABBCCUL;
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var (buffer, offset, left) = presenter.Run(() =>
            {
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                var entry = dump ? pending.Add(0, address, 8) : pending.AddWrite(33, address, 8);
                pending.Register(entry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
                {
                    if (dump) presenter.InvokeMethod("PublishOcclusionDump", address, 1u, 8u, 37UL);
                    else Assert.True(harness.Memory.TryWrite(address, BitConverter.GetBytes(0x5566778899AABBCCUL)));
                }));
                harness.Scheduler.Flush();
                if (deviceAddress)
                {
                    using var preparation = presenter.RenderHost.BeginPreparation();
                    var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
                    presenter.RenderHost.PrepareDeviceAddresses();
                    presenter.RenderHost.BindResources(prepared);
                    var found = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 32));
                    return (found, found.Offset(address), pending.Count);
                }

                var (obtained, obtainedOffset) = harness.Cache.ObtainBuffer(address, 32, false);
                return (obtained, obtainedOffset, pending.Count);
            });
            harness.Finish();
            var gpuValue = BinaryPrimitives.ReadUInt64LittleEndian(harness.ReadBack(buffer, offset, 8));
            Assert.Equal(expected, gpuValue);
            Assert.Equal(0, left);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    // A held command-processor write with a known payload overlays GPU reads (buffer binding and planned device
    // addresses) and is absorbed by an enclosing GPU write without stalling the scheduler on its tick, while
    // keeping guest memory untouched until the tick finishes and never clobbering later GPU-written bytes.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void HeldWriteWithPayloadOverlaysAndAbsorbsWithoutGpuWait(bool gpuWrite, bool deviceAddress)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite) + 0x40;
        harness.Write(address, BitConverter.GetBytes(0x1111111111111111UL));
        var payload = BitConverter.GetBytes(0x5566778899AABBCCUL);
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3);
        var snapshot = new ResourceSnapshot
        {
            DeviceAddressRanges = [new DeviceAddressRange(0, address, 32, true, false)],
        };
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var (buffer, offset, leftAfterObtain) = presenter.Run(() =>
            {
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                // Queue a held write on the currently open (unsubmitted) tick; waiting on it would force a flush and drain.
                var entry = pending.AddWrite(0, address, (ulong)payload.Length, payload);
                pending.Register(entry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
                {
                    if (entry.SupersededByGpu) return;
                    Assert.True(harness.Memory.TryWrite(entry.Address, payload));
                }), harness.Scheduler.CurrentTick);

                if (deviceAddress)
                {
                    using var preparation = presenter.RenderHost.BeginPreparation();
                    var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
                    presenter.RenderHost.PrepareDeviceAddresses();
                    presenter.RenderHost.BindResources(prepared);
                    var found = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 32));
                    return (found, found.Offset(address), pending.Count);
                }

                var (obtained, obtainedOffset) = harness.Cache.ObtainBuffer(address, 32, isWritten: gpuWrite);
                var countAfterObtain = pending.Count;
                if (gpuWrite)
                {
                    // Overwrite the upper dword on the GPU while leaving the lower dword from the held write intact.
                    obtained.Fill(obtainedOffset + 4, 4, 0xCAFEBABEu);
                }
                return (obtained, obtainedOffset, countAfterObtain);
            });

            // The held write stayed pending during ObtainBuffer / BindResources (no synchronous GPU wait).
            Assert.Equal(1, leftAfterObtain);
            harness.Finish();

            var gpuValue = BinaryPrimitives.ReadUInt64LittleEndian(harness.ReadBack(buffer, offset, 8));
            if (gpuWrite)
            {
                // The superseded held write skipped host TryWrite on completion; a CPU read synchronizes from the GPU buffer.
                Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 8));
            }
            var guestValue = BinaryPrimitives.ReadUInt64LittleEndian(harness.Read(address, 8));
            var expected = gpuWrite ? 0xCAFEBABE99AABBCCUL : 0x5566778899AABBCCUL;
            Assert.Equal(expected, gpuValue);
            Assert.Equal(expected, guestValue);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    // Worker read validation must overlay registered held writes so unrelated or matching held writes
    // never invalidate resolved draws, while changed bytes or non-held publications still invalidate them.
    [Fact]
    public void ValidateWorkerReadsKeepsMatchingHeldWritesValidAndRejectsChangedOrNonHeldOverlaps()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var baseAddress = harness.MapBacked(0x10000, ReadWrite);
        var clockAddress = baseAddress + 0x40;
        var target = baseAddress + 0x100;
        var unrelated = baseAddress + 0x180;
        var other = baseAddress + 0x200;
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                var host = (ICommandStreamHost)presenter.Instance;
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");

                // Register a non-held publication (e.g. a pending clock/dump) on the current tick.
                var clockEntry = pending.Add(0, clockAddress, 8);
                pending.Register(clockEntry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(clockEntry, static () => { }),
                    harness.Scheduler.CurrentTick);

                // Register a held write at target before sequence 20.
                var initialBytes = BitConverter.GetBytes(0x11223344u);
                var heldEntry = pending.AddWrite(0, target, (ulong)initialBytes.Length, initialBytes, streamSequence: 10L);
                pending.Register(heldEntry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(heldEntry, () =>
                    Assert.True(harness.Memory.TryWrite(target, initialBytes))), harness.Scheduler.CurrentTick);

                // Worker resolved at sequence 20 seeing initialBytes at target and zeros at unrelated.
                var reads = new ResolveReadLog();
                host.BeginWorkerResolve(20L, reads);
                reads.Add(target, initialBytes);
                reads.Add(unrelated, new byte[4]);
                host.EndWorkerResolve();

                // Registering an unrelated held write bumps Ordinal, yet ValidateWorkerReads stays true.
                var otherBytes = BitConverter.GetBytes(0x55667788u);
                var otherEntry = pending.AddWrite(0, other, (ulong)otherBytes.Length, otherBytes, streamSequence: 25L);
                pending.Register(otherEntry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(otherEntry, () =>
                    Assert.True(harness.Memory.TryWrite(other, otherBytes))), harness.Scheduler.CurrentTick);

                Assert.NotEqual(reads.Publications, pending.Ordinal);
                Assert.True(host.ValidateWorkerReads(reads));

                // A later held write at sequence 15 changing target's bytes invalidates the resolve.
                var changedBytes = BitConverter.GetBytes(0x99AABBCCu);
                var changedEntry = pending.AddWrite(0, target, (ulong)changedBytes.Length, changedBytes, streamSequence: 15L);
                pending.Register(changedEntry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(changedEntry, () =>
                    Assert.True(harness.Memory.TryWrite(target, changedBytes))), harness.Scheduler.CurrentTick);
                Assert.False(host.ValidateWorkerReads(reads));

                // Overlapping the non-held publication invalidates the resolve.
                var clockReads = new ResolveReadLog();
                host.BeginWorkerResolve(30L, clockReads);
                clockReads.Add(clockAddress, new byte[8]);
                host.EndWorkerResolve();
                var bumpEntry = pending.AddWrite(0, other + 0x10, (ulong)otherBytes.Length, otherBytes, streamSequence: 35L);
                pending.Register(bumpEntry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(bumpEntry, static () => { }),
                    harness.Scheduler.CurrentTick);
                Assert.False(host.ValidateWorkerReads(clockReads));

                harness.Scheduler.FinishMemoryAccess();
                Assert.Equal(0, pending.Count);
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }
}
