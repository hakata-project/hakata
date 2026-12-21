using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Main;
using NAudio.Wave;
using Xunit;

namespace Hakata.Tests;

public sealed class MacOsEdgeCaseAndConcurrencyTests : SelfTestBase
{
    #region 1. Crypto & Permission Isolation

    [Fact]
    public void MacOsPermissionService_Check_EvaluatesOnlyRequestedKind_AndLeavesOtherProbesUntouched()
    {
        WithTempHome(_ =>
        {
            var settingsService = new SettingsService(new AppSettings { PersistenceDisabled = true });
            var probe = new CountingMacOsPermissionProbe
            {
                AccessibilityTrusted = false,
                InputMonitoringGranted = true,
                MicrophoneAuthStatus = 3,
                KeychainStatus = 0,
            };
            var service = new MacOsPermissionService(probe, settingsService, _ => { });

            // Constructor must not eagerly touch any native probe.
            Assert.Equal(0, probe.AccessibilityChecks);
            Assert.Equal(0, probe.InputMonitoringChecks);
            Assert.Equal(0, probe.MicrophoneChecks);
            Assert.Equal(0, probe.KeychainChecks);

            service.Check(MacOsPermissionKind.Accessibility);
            Assert.Equal(1, probe.AccessibilityChecks);
            Assert.Equal(0, probe.InputMonitoringChecks);
            Assert.Equal(0, probe.MicrophoneChecks);
            Assert.Equal(0, probe.KeychainChecks);

            service.Check(MacOsPermissionKind.Microphone);
            Assert.Equal(1, probe.AccessibilityChecks);
            Assert.Equal(0, probe.InputMonitoringChecks);
            Assert.Equal(1, probe.MicrophoneChecks);
            Assert.Equal(0, probe.KeychainChecks);

            service.Check(MacOsPermissionKind.InputMonitoring);
            Assert.Equal(1, probe.AccessibilityChecks);
            Assert.Equal(1, probe.InputMonitoringChecks);
            Assert.Equal(1, probe.MicrophoneChecks);
            Assert.Equal(0, probe.KeychainChecks);

            service.Check(MacOsPermissionKind.Keychain);
            Assert.Equal(1, probe.AccessibilityChecks);
            Assert.Equal(1, probe.InputMonitoringChecks);
            Assert.Equal(1, probe.MicrophoneChecks);
            Assert.Equal(1, probe.KeychainChecks);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(64)]
    public void KeyProtector_Non32ByteMasterKey_NeverReportsAvailableAndPreservesPlaintextWithoutCorrupting(int malformedLength)
    {
        var malformedKey = malformedLength == 0 ? [] : RandomNumberGenerator.GetBytes(malformedLength);
        var backend = new MalformedLengthKeychainBackend(malformedKey);

        using var scope = KeyProtector.UseTestBackend(backend);

        Assert.False(backend.IsAvailable);
        Assert.False(KeyProtector.Available);

        const string apiKey = "sk-non32-fallback-plaintext";
        Assert.Equal(apiKey, KeyProtector.Protect(apiKey));
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(new byte[40])));

        // Even if an external backend returned a non-32-byte key despite reporting available,
        // KeyProtector refuses weak/oversized key material and leaves the secret untouched.
        var misleadingBackend = new DirectReturnKeychainBackend(malformedKey);
        using var misleadingScope = KeyProtector.UseTestBackend(misleadingBackend);
        Assert.Equal(apiKey, KeyProtector.Protect(apiKey));
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(new byte[40])));

        if (!OperatingSystem.IsMacOS())
        {
            Assert.False(NativeMacOsKeychainBackend.Instance.IsAvailable);
            Assert.Equal(-25291, NativeMacOsKeychainBackend.Instance.ProbeStatus());
            Assert.Null(NativeMacOsKeychainBackend.Instance.TryGetMasterKey());
            Assert.Null(NativeMacOsKeychainBackend.Instance.GetOrCreateMasterKey());
        }
    }

    [Fact]
    public async Task KeyProtector_ConcurrentFirstRunRace_HandlesDuplicateItemAndDecryptsAllEnvelopes()
    {
        const int threads = 8;
        var ct = TestContext.Current.CancellationToken;
        using var backend = new RacingDuplicateItemKeychainBackend(threads);
        using var scope = KeyProtector.UseTestBackend(backend);

        Assert.True(KeyProtector.Available);

        var tasks = Enumerable.Range(0, threads).Select(i => Task.Run(() =>
        {
            var secret = $"sk-concurrent-secret-{i}-payload";
            var sealedValue = KeyProtector.Protect(secret);
            return (secret, sealedValue);
        }, ct)).ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(threads - 1, backend.DuplicateCollisionCount);
        foreach (var (secret, sealedValue) in results)
        {
            Assert.StartsWith("enc:v1:", sealedValue, StringComparison.Ordinal);
            Assert.Equal(secret, KeyProtector.Unprotect(sealedValue));
        }
    }

    [Fact]
    public void KeyProtector_CrossOsAndTruncatedPayloads_ReturnEmptyString()
    {
        using var backend = new RacingDuplicateItemKeychainBackend();
        using var scope = KeyProtector.UseTestBackend(backend);

        Assert.Equal("", KeyProtector.Unprotect("enc:v1:"));
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:!!!not-valid-base64!!!"));
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(Array.Empty<byte>())));
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String([0x4B])));
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(new byte[13]))); // version + nonce, no tag
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(new byte[28]))); // 1 + 12 + 15 truncated tag

        // Windows DPAPI blobs start with ASN.1 / DPAPI version prefix (0x01 0x00 0x00 0x00), not macOS 0x4B.
        var dpapiShaped = new byte[64];
        dpapiShaped[0] = 0x01;
        dpapiShaped[1] = 0x00;
        dpapiShaped[2] = 0x00;
        dpapiShaped[3] = 0x00;
        RandomNumberGenerator.Fill(dpapiShaped.AsSpan(4));
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(dpapiShaped)));

        if (OperatingSystem.IsWindows())
        {
            var macSealed = KeyProtector.Protect("sk-mac-envelope-for-windows-check");
            scope.Dispose();

            // On Windows DPAPI backend, a macOS 0x4B envelope must return "" instead of crashing or leaking.
            Assert.Equal("", KeyProtector.Unprotect(macSealed));
        }
    }

    #endregion

    #region 2. IPC & Filesystem Boundaries

    [Fact]
    public void MacOsInstanceIpc_ResolveSocketPath_EnforcesExact100Vs101ByteSunPathBoundaryAndUnicodeAndTmpAliasing()
    {
        // Canonical up front: /tmp resolves to /private/tmp, which would add 8 bytes to the measured path.
        var tempRoot = MacOsInstanceIpc.CanonicalizeMacOsPath(Path.Combine(Path.GetTempPath(), "hk-ipc-bnd"));
        var suffixLen = Path.DirectorySeparatorChar.ToString().Length + "ipc.sock".Length; // 9 UTF-8 bytes

        // Build canonical profile path whose direct "<profile>/ipc.sock" is exactly 100 vs 101 UTF-8 bytes.
        var prefixBase = Path.Combine(tempRoot, "p");
        var prefixBaseBytes = Encoding.UTF8.GetByteCount(prefixBase);
        var exactPad = MacOsInstanceIpc.MaxSunPathBytes - suffixLen - prefixBaseBytes;
        Assert.True(exactPad > 0, $"Unexpected temp root length: {prefixBase}");

        var profileAt100 = prefixBase + new string('a', exactPad);
        var profileAt101 = prefixBase + new string('b', exactPad + 1);

        var resolved100 = MacOsInstanceIpc.ResolveSocketPath(profileAt100, getEuidOverride: () => 501, tempRootOverride: "/tmp");
        var resolved101 = MacOsInstanceIpc.ResolveSocketPath(profileAt101, getEuidOverride: () => 501, tempRootOverride: "/tmp");

        Assert.Equal(MacOsInstanceIpc.MaxSunPathBytes, Encoding.UTF8.GetByteCount(resolved100));
        Assert.EndsWith("ipc.sock", resolved100, StringComparison.Ordinal);

        Assert.True(Encoding.UTF8.GetByteCount(resolved101) <= MacOsInstanceIpc.MaxSunPathBytes);
        Assert.StartsWith("/private/tmp/hakata-501/", resolved101.Replace('\\', '/'), StringComparison.Ordinal);
        Assert.Contains(MacOsInstanceIpc.ProfileHash12(profileAt101), resolved101, StringComparison.Ordinal);

        // Multi-byte Unicode path with char length <= 100 but UTF-8 byte length > 100 must use hashed fallback.
        var unicodeProfile = "/Users/u/" + new string('漢', 35); // 9 + 35 = 44 chars, 9 + 105 = 114 UTF-8 bytes
        Assert.True((unicodeProfile + "/ipc.sock").Length <= MacOsInstanceIpc.MaxSunPathBytes);
        Assert.True(Encoding.UTF8.GetByteCount(unicodeProfile + "/ipc.sock") > MacOsInstanceIpc.MaxSunPathBytes);

        var unicodeResolved = MacOsInstanceIpc.ResolveSocketPath(
            unicodeProfile,
            getEuidOverride: () => 501,
            tempRootOverride: "/tmp");
        Assert.True(Encoding.UTF8.GetByteCount(unicodeResolved) <= MacOsInstanceIpc.MaxSunPathBytes);
        Assert.StartsWith("/private/tmp/hakata-501/", unicodeResolved.Replace('\\', '/'), StringComparison.Ordinal);
        Assert.Contains(MacOsInstanceIpc.ProfileHash12(unicodeProfile), unicodeResolved, StringComparison.Ordinal);

        // /tmp and /private/tmp fallback resolution must match across all OSes, and ProfileHash12 matches on Unix.
        var longSegment = new string('x', 110);
        var tmpProfile = "/tmp/hakata-" + longSegment;
        var privateTmpProfile = "/private/tmp/hakata-" + longSegment;
        Assert.Equal(privateTmpProfile, MacOsInstanceIpc.CanonicalizeMacOsPath(tmpProfile));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(MacOsInstanceIpc.ProfileHash12(tmpProfile), MacOsInstanceIpc.ProfileHash12(privateTmpProfile));
        Assert.Equal(
            MacOsInstanceIpc.ResolveSocketPath(longProfileForAliasFallback(longSegment), getEuidOverride: () => 501, tempRootOverride: "/tmp"),
            MacOsInstanceIpc.ResolveSocketPath(longProfileForAliasFallback(longSegment), getEuidOverride: () => 501, tempRootOverride: "/private/tmp"));

        static string longProfileForAliasFallback(string segment) => Path.Combine(Path.GetTempPath(), "hakata-" + segment);
    }

    [Fact]
    public async Task MacOsInstanceIpc_RapidConcurrentClientsAndConcurrentDispose_CompletesWithoutObjectDisposedException()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseDir = Path.Combine(Path.GetTempPath(), "hk-ipc-conc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(baseDir);
        try
        {
            var sockPath = Path.Combine(baseDir, "hakata-501", "conc.sock");
            Assert.True(Encoding.UTF8.GetByteCount(sockPath) <= MacOsInstanceIpc.MaxSunPathBytes);

            // Oversized socketPath (> 100 UTF-8 bytes) must fail cleanly on both server start and client send.
            var oversizedSock = Path.Combine(baseDir, "hakata-501", new string('z', 95) + ".sock");
            Assert.True(Encoding.UTF8.GetByteCount(oversizedSock) > MacOsInstanceIpc.MaxSunPathBytes);
            Assert.False(MacOsInstanceIpc.TryStartServerAtSocketPath(oversizedSock, baseDir, _ => { }, out var nullServer));
            Assert.Null(nullServer);
            Assert.False(MacOsInstanceIpc.TrySendCommandToSocketPath(oversizedSock, MacOsInstanceIpc.RaiseCommand));

            int receivedCount = 0;
            var firstAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ok = MacOsInstanceIpc.TryStartServerAtSocketPath(
                sockPath,
                profileDir: Path.Combine(baseDir, "profile"),
                onCommand: cmd =>
                {
                    if (cmd == MacOsInstanceIpc.RaiseCommand || cmd == MacOsInstanceIpc.QuickTranslateCommand)
                    {
                        if (Interlocked.Increment(ref receivedCount) >= 2)
                            firstAccepted.TrySetResult();
                    }
                },
                out var server,
                getPeerUidOverride: _ => 501,
                getExpectedUidOverride: () => 501);

            Assert.True(ok);
            Assert.NotNull(server);

            var clientTasks = Enumerable.Range(0, 24).Select(i => Task.Run(() =>
            {
                var cmd = (i & 1) == 0 ? MacOsInstanceIpc.RaiseCommand : MacOsInstanceIpc.QuickTranslateCommand;
                try
                {
                    return MacOsInstanceIpc.TrySendCommandToSocketPath(sockPath, cmd, timeoutMs: 2000);
                }
                catch (SocketException)
                {
                    return false;
                }
            }, ct)).ToArray();

            await firstAccepted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Dispose while rapid concurrent client tasks are running/completing; must never throw ObjectDisposedException.
            var disposeEx = Record.Exception(() =>
            {
                server!.Dispose();
                server.Dispose();
            });
            Assert.Null(disposeEx);

            await Task.WhenAll(clientTasks);
            Assert.True(Volatile.Read(ref receivedCount) >= 1);
            Assert.False(File.Exists(sockPath));
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    #endregion

    #region 3. ABI & Audio

    [Fact]
    public void NativeStructLayouts_MatchAppleCAbiSizesAndOffsets()
    {
        Assert.Equal(40, Marshal.SizeOf<MacOsAudioToolbox.AudioStreamBasicDescription>());
        Assert.Equal(16, Marshal.SizeOf<MacOsAudioToolbox.AudioBuffer>());
        Assert.Equal(24, Marshal.SizeOf<MacOsAudioToolbox.AudioBufferList>());
        Assert.Equal(0, MacOsAudioToolbox.OffsetAudioDataBytesCapacity);
        Assert.Equal(8, MacOsAudioToolbox.OffsetAudioData);
        Assert.Equal(16, MacOsAudioToolbox.OffsetAudioDataByteSize);

        var interopType = typeof(MacOsInterop);
        var blockLiteralType = interopType.GetNestedType("BlockLiteral", BindingFlags.NonPublic)!;
        var blockDescriptorType = interopType.GetNestedType("BlockDescriptor", BindingFlags.NonPublic)!;
        Assert.NotNull(blockLiteralType);
        Assert.NotNull(blockDescriptorType);
        Assert.Equal(32, Marshal.SizeOf(blockLiteralType));
        Assert.Equal(16, Marshal.SizeOf(blockDescriptorType));

        var hotkeyType = typeof(MacOsGlobalHotkeyBackend);
        var eventTypeSpecType = hotkeyType.GetNestedType("EventTypeSpec", BindingFlags.NonPublic)!;
        var eventHotKeyIdType = hotkeyType.GetNestedType("EventHotKeyID", BindingFlags.NonPublic)!;
        Assert.NotNull(eventTypeSpecType);
        Assert.NotNull(eventHotKeyIdType);
        Assert.Equal(8, Marshal.SizeOf(eventTypeSpecType));
        Assert.Equal(8, Marshal.SizeOf(eventHotKeyIdType));
    }

    [Fact]
    public void MacOsGlobalHotkeyBackend_TryMapVirtualKeyToMacKeyCode_CoversAnsiKeysAndF1ThroughF20()
    {
        // ANSI letter and digit keys
        Assert.True(MacOsGlobalHotkeyBackend.TryMapVirtualKeyToMacKeyCode('A', out var keyA));
        Assert.Equal(0x00u, keyA);
        Assert.True(MacOsGlobalHotkeyBackend.TryMapVirtualKeyToMacKeyCode('S', out var keyS));
        Assert.Equal(0x01u, keyS);
        Assert.True(MacOsGlobalHotkeyBackend.TryMapVirtualKeyToMacKeyCode('Z', out var keyZ));
        Assert.Equal(0x06u, keyZ);
        Assert.True(MacOsGlobalHotkeyBackend.TryMapVirtualKeyToMacKeyCode('0', out var key0));
        Assert.Equal(0x1Du, key0);
        Assert.True(MacOsGlobalHotkeyBackend.TryMapVirtualKeyToMacKeyCode('9', out var key9));
        Assert.Equal(0x19u, key9);

        // F1..F20 (Windows VK_F1 = 0x70 .. VK_F20 = 0x83) all map to unique macOS virtual keycodes.
        var fKeyCodes = new HashSet<uint>();
        for (uint vk = 0x70u; vk <= 0x83u; vk++)
        {
            Assert.True(MacOsGlobalHotkeyBackend.TryMapVirtualKeyToMacKeyCode(vk, out var macCode), $"Expected mapping for VK 0x{vk:X2}");
            Assert.True(fKeyCodes.Add(macCode), $"Duplicate macOS keycode 0x{macCode:X2} for VK 0x{vk:X2}");
        }
        Assert.Equal(20, fKeyCodes.Count);

        Assert.False(MacOsGlobalHotkeyBackend.TryMapVirtualKeyToMacKeyCode(0u, out _));
        Assert.False(MacOsGlobalHotkeyBackend.TryMapVirtualKeyToMacKeyCode(0xFFFFu, out _));
    }

    [Fact]
    public void MacOsGlobalHotkeyBackend_ProcessModifierEvent_HandlesPlainKeyDownChordsAndExtraModifiers()
    {
        const ulong shiftFlag = 0x00020000UL;
        const ulong optionFlag = 0x00080000UL;
        const ulong commandFlag = 0x00100000UL;

        using var backend = new MacOsGlobalHotkeyBackend();
        backend.SetTargetModifierFlagsForTest(HotkeyModifiers.Win);

        // 1. Plain unmodified CGEventKeyDown followed by Cmd down -> Cmd up fires cleanly.
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventKeyDown, 0UL));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag));
        Assert.True(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, 0UL));

        // 2. Cmd down -> Cmd+A KeyDown -> Cmd up cancels, and subsequent standalone Cmd down -> up fires.
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventKeyDown, commandFlag));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, 0UL));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag));
        Assert.True(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, 0UL));

        // 3. Multi-modifier chord build-up and staggered release (Cmd+Shift: Cmd -> Cmd+Shift -> Shift up -> Cmd up).
        backend.SetTargetModifierFlagsForTest(HotkeyModifiers.Win | HotkeyModifiers.Shift);
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag | shiftFlag));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag));
        Assert.True(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, 0UL));

        // Extra Option modifier cancels the chord, and state resets cleanly after full release.
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag | shiftFlag));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag | shiftFlag | optionFlag));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag | shiftFlag));
        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, 0UL));

        Assert.False(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, commandFlag | shiftFlag));
        Assert.True(backend.ProcessModifierEvent(MacOsGlobalHotkeyBackend.CGEventFlagsChanged, 0UL));
    }

    [Fact]
    public void MacOsAudioToolbox_BuildPcmAsbd_HandlesPcmFloatExtensibleAndRejectsInvalidFormats()
    {
        // PCM 8-bit unsigned packed (no signed-integer flag)
        var pcm8 = MacOsAudioToolbox.BuildPcmAsbd(new WaveFormat(8000, 8, 1));
        Assert.Equal(MacOsAudioToolbox.FormatLinearPcm, pcm8.FormatId);
        Assert.Equal(MacOsAudioToolbox.FormatFlagIsPacked, pcm8.FormatFlags);
        Assert.Equal(8u, pcm8.BitsPerChannel);
        Assert.Equal(1u, pcm8.BytesPerFrame);

        // PCM 16 / 24 / 32 signed packed
        foreach (int bits in new[] { 16, 24, 32 })
        {
            var asbd = MacOsAudioToolbox.BuildPcmAsbd(new WaveFormat(48000, bits, 2));
            Assert.Equal(MacOsAudioToolbox.FormatLinearPcm, asbd.FormatId);
            Assert.Equal(MacOsAudioToolbox.FormatFlagIsSignedInteger | MacOsAudioToolbox.FormatFlagIsPacked, asbd.FormatFlags);
            Assert.Equal((uint)bits, asbd.BitsPerChannel);
            Assert.Equal(2u, asbd.ChannelsPerFrame);
            Assert.Equal((uint)(2 * (bits / 8)), asbd.BytesPerFrame);
            Assert.Equal(asbd.BytesPerFrame, asbd.BytesPerPacket);
        }

        // IEEE float 32-bit and 64-bit
        var float32 = MacOsAudioToolbox.BuildPcmAsbd(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        Assert.Equal(MacOsAudioToolbox.FormatFlagIsFloat | MacOsAudioToolbox.FormatFlagIsPacked, float32.FormatFlags);
        Assert.Equal(32u, float32.BitsPerChannel);
        Assert.Equal(8u, float32.BytesPerFrame);

        var float64 = MacOsAudioToolbox.BuildPcmAsbd(WaveFormat.CreateCustomFormat(WaveFormatEncoding.IeeeFloat, 48000, 2, 48000 * 16, 16, 64));
        Assert.Equal(MacOsAudioToolbox.FormatFlagIsFloat | MacOsAudioToolbox.FormatFlagIsPacked, float64.FormatFlags);
        Assert.Equal(64u, float64.BitsPerChannel);
        Assert.Equal(16u, float64.BytesPerFrame);

        // WAVE_FORMAT_EXTENSIBLE wrapping PCM
        var extPcm = MacOsAudioToolbox.BuildPcmAsbd(new WaveFormatExtensible(48000, 24, 2));
        Assert.Equal(MacOsAudioToolbox.FormatFlagIsSignedInteger | MacOsAudioToolbox.FormatFlagIsPacked, extPcm.FormatFlags);
        Assert.Equal(24u, extPcm.BitsPerChannel);

        // Invalid formats throw deterministic validation exceptions
        Assert.Throws<ArgumentNullException>(() => MacOsAudioToolbox.BuildPcmAsbd(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => MacOsAudioToolbox.BuildPcmAsbd(WaveFormat.CreateCustomFormat(WaveFormatEncoding.Pcm, 0, 1, 0, 2, 16)));
        Assert.Throws<ArgumentOutOfRangeException>(() => MacOsAudioToolbox.BuildPcmAsbd(WaveFormat.CreateCustomFormat(WaveFormatEncoding.Pcm, 44100, 0, 0, 2, 16)));
        Assert.Throws<ArgumentOutOfRangeException>(() => MacOsAudioToolbox.BuildPcmAsbd(WaveFormat.CreateCustomFormat(WaveFormatEncoding.Pcm, 44100, 17, 44100 * 34, 34, 16)));
        Assert.Throws<NotSupportedException>(() => MacOsAudioToolbox.BuildPcmAsbd(WaveFormat.CreateALawFormat(8000, 1)));
        Assert.Throws<NotSupportedException>(() => MacOsAudioToolbox.BuildPcmAsbd(new WaveFormat(44100, 12, 1)));
    }

    [Fact]
    public async Task MacOsAudioPlayer_ConcurrentInitPlayStopDisposeStress_ThrowsNoUnhandledRaces()
    {
        var ct = TestContext.Current.CancellationToken;
        using var player = new MacOsAudioPlayer();
        var wave = new RawSourceWaveStream(new MemoryStream(new byte[4800]), new WaveFormat(24000, 16, 1));

        using var barrier = new Barrier(6);
        var activeWorkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new List<Task>(6);
        for (int i = 0; i < 6; i++)
        {
            int worker = i;
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait(ct);
                for (int iter = 0; iter < 15; iter++)
                {
                    if (iter == 2)
                        activeWorkStarted.TrySetResult();
                    try
                    {
                        switch ((worker + iter) % 5)
                        {
                            case 0:
                                player.Init(wave);
                                break;
                            case 1:
                                player.Play();
                                break;
                            case 2:
                                player.Pause();
                                break;
                            case 3:
                                player.Stop();
                                break;
                            case 4:
                                player.Volume = 0.5f;
                                break;
                        }
                    }
                    catch (PlatformNotSupportedException) when (!OperatingSystem.IsMacOS())
                    {
                    }
                    catch (InvalidOperationException)
                    {
                        // Expected when Play() runs without an active queue or after Dispose().
                    }
                }
            }, ct));
        }

        // Trigger concurrent Dispose while workers are actively cycling operations
        await activeWorkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        player.Dispose();
        player.Dispose();

        await Task.WhenAll(tasks);
        Assert.Equal(PlaybackState.Stopped, player.PlaybackState);
    }

    #endregion

    #region 4. UI, Shortcuts & Localization

    [Fact]
    public void CursorPopupPositioner_ConvertQuartzDipToPixelPoint_HandlesNegativeQuartzAndMixedDpiMonitors()
    {
        // Primary display 1920x1080 @ 2.0x scaling -> logical DIP bounds [0,0 .. 960,540), pixel [0,0 .. 1920,1080)
        // Secondary display positioned to the LEFT of primary: pixel X=-2560, Width=2560, Height=1440 @ 1.0x scaling
        // Logical DIP bounds [-2560, -100 .. 0, 1340)
        var primary = CreateTestScreen(
            scaling: 2.0,
            bounds: new PixelRect(0, 0, 1920, 1080),
            workingArea: new PixelRect(0, 0, 1920, 1040),
            isPrimary: true);

        var leftSecondary = CreateTestScreen(
            scaling: 1.0,
            bounds: new PixelRect(-2560, -100, 2560, 1440),
            workingArea: new PixelRect(-2560, -100, 2560, 1400),
            isPrimary: false);

        IReadOnlyList<Screen> screens = [primary, leftSecondary];

        // Point inside negative-coordinate 1x left display
        var onLeft = CursorPopupPositioner.ConvertQuartzDipToPixelPoint(screens, primary, dipX: -1200.0, dipY: 250.0);
        Assert.Equal(new PixelPoint(-1200, 250), onLeft);

        // Point inside 2x primary display
        var onPrimary = CursorPopupPositioner.ConvertQuartzDipToPixelPoint(screens, primary, dipX: 300.5, dipY: 200.0);
        Assert.Equal(new PixelPoint(601, 400), onPrimary);

        // Out-of-bounds negative DIP coordinate clamps to nearest monitor (leftSecondary)
        var outsideLeft = CursorPopupPositioner.ConvertQuartzDipToPixelPoint(screens, primary, dipX: -2700.0, dipY: -150.0);
        Assert.Equal(new PixelPoint(-2700, -150), outsideLeft);
    }

    [Fact]
    public async Task DictationViewModel_DeniedAndUnavailableMicrophone_EmitLocalizedErrorAndSpeechTabRoute()
    {
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SpeechUrl = "https://api.example.com/v1/audio",
            };
            using var history = new History(null);
            using var coordinator = new TranslationCoordinator(new FixedTranslationProvider(), settings, history);
            var recorder = new NoOpRecorder();

            string lastStatus = "";
            bool lastIsError = false;
            int? lastTab = null;
            var sink = new StatusSink(
                msg => lastStatus = msg,
                err => lastIsError = err,
                _ => { },
                tab => lastTab = tab);

            var perm = new StaticMicPermissionService(
                new MacOsPermissionStatus(MacOsPermissionKind.Microphone, MacOsPermissionState.Denied, false, true));

            using var vm = new DictationViewModel(
                recorder,
                new NoOpSpeechProvider(),
                coordinator,
                settings,
                sink,
                _ => { },
                _ => { },
                macOsPermissions: perm);

            await vm.ToggleMicCommand.ExecuteAsync(null);

            Assert.True(lastIsError);
            Assert.Equal(ProviderErrors.SpeechTab, lastTab);
            Assert.True(vm.CanOpenMicrophoneSettings);
            var expectedDenied = Loc.T("VM_Dictation_MicUnavailable", Loc.T("Settings_MacOs_Microphone_Detail_Denied"));
            Assert.Equal(expectedDenied, lastStatus);
        });
    }

    [AvaloniaFact]
    public void QuickTranslateViewModel_LiveSnapshotChanged_RefreshesCanInsertShowPasteButtonAndPasteTip()
    {
        WithTempHome(_ =>
        {
            var settingsService = new SettingsService(new AppSettings { PersistenceDisabled = true });
            using var history = new History(null);
            using var coordinator = new TranslationCoordinator(new FixedTranslationProvider(), settingsService.Settings, history);
            var probe = new CountingMacOsPermissionProbe { AccessibilityTrusted = false };
            var permService = new MacOsPermissionService(probe, settingsService, _ => { });
            permService.GetSnapshot();

            using var qvm = new QuickTranslateViewModel(
                settingsService,
                coordinator,
                history,
                macOsPermissions: permService);
            qvm.MacOsAccessibilityOverride = () => permService.Check(MacOsPermissionKind.Accessibility).State == MacOsPermissionState.Granted;
            qvm.TargetWindow = new IntPtr(0x1234);
            qvm.OutputText = "Translated output";

            Assert.False(qvm.CanInsert);
            Assert.True(qvm.ShowPasteButton);
            var missingTip = qvm.PasteTip;
            Assert.Contains("Accessibility", missingTip, StringComparison.OrdinalIgnoreCase);

            var changedProps = new HashSet<string>(StringComparer.Ordinal);
            qvm.PropertyChanged += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.PropertyName))
                    changedProps.Add(e.PropertyName);
            };

            probe.AccessibilityTrusted = true;
            permService.Check(MacOsPermissionKind.Accessibility);
            Dispatcher.UIThread.RunJobs();

            Assert.True(qvm.CanInsert);
            Assert.True(qvm.ShowPasteButton);
            Assert.NotEqual(missingTip, qvm.PasteTip);
            Assert.Contains(nameof(QuickTranslateViewModel.CanInsert), changedProps);
            Assert.Contains(nameof(QuickTranslateViewModel.ShowPasteButton), changedProps);
            Assert.Contains(nameof(QuickTranslateViewModel.PasteTip), changedProps);
        });
    }

    [Theory]
    [InlineData("Alt+S", "Alt+S")]
    [InlineData("Win+F", "Win+F")]
    [InlineData("cmd+t", "Win+T")]
    public void SettingsViewModel_GlobalHotkeyDisplay_PreservesRawDraftUntilCommit(string rawDraft, string expectedCommittedCanonical)
    {
        WithTempHome(_ =>
        {
            var settingsService = new SettingsService(new AppSettings { PersistenceDisabled = true });
            using var http = new HttpClient();
            using var vm = new SettingsViewModel(settingsService, http, isMacOsOverride: true);

            vm.GlobalHotkeyDisplay = rawDraft;

            // Mid-typing draft is preserved verbatim without rewriting the text box caret position.
            Assert.Equal(rawDraft, vm.GlobalHotkeyDisplay);
            Assert.Equal(expectedCommittedCanonical, vm.GlobalHotkey);

            vm.CommitGlobalHotkeyDisplay();
            var formatted = GlobalHotkeyParser.FormatDisplay(expectedCommittedCanonical, isMacOs: true);
            Assert.Equal(formatted, vm.GlobalHotkeyDisplay);
        });
    }

    [AvaloniaFact]
    public void HeadlessUi_ContextMenuNuancesGestures_MatchShortcutPlatformPrimaryModifier()
    {
        WithTempHome(_ =>
        {
            var expectedGesture = new KeyGesture(Key.I, ShortcutPlatform.PrimaryModifier);

            var workspace = new TranslationWorkspace();
            var hostWin = new Window { Content = workspace, Width = 800, Height = 500 };
            hostWin.Show();
            try
            {
                var inputBox = workspace.FindControl<TextBox>("InputBox");
                var outputBox = workspace.FindControl<TextBox>("OutputBox");
                Assert.NotNull(inputBox);
                Assert.NotNull(outputBox);

                var inputNuances = Assert.IsType<MenuFlyout>(inputBox!.ContextFlyout)
                    .Items.OfType<MenuItem>().First(m => m.Name == "InputNuancesItem");
                var outputNuances = Assert.IsType<MenuFlyout>(outputBox!.ContextFlyout)
                    .Items.OfType<MenuItem>().First(m => m.Name == "OutputNuancesItem");

                Assert.Equal(expectedGesture, inputNuances.InputGesture);
                Assert.Equal(expectedGesture, outputNuances.InputGesture);
            }
            finally
            {
                hostWin.Close();
            }

            var settingsService = new SettingsService(new AppSettings { PersistenceDisabled = true });
            using var history = new History(null);
            using var coordinator = new TranslationCoordinator(new FixedTranslationProvider(), settingsService.Settings, history);
            using var qvm = new QuickTranslateViewModel(settingsService, coordinator, history);
            var quickWin = new QuickTranslateWindow(qvm);
            quickWin.Show();
            try
            {
                var sourceBox = quickWin.FindControl<TextBox>("SourceBox");
                var outputBox = quickWin.FindControl<TextBox>("OutputBox");
                Assert.NotNull(sourceBox);
                Assert.NotNull(outputBox);

                var quickSourceNuances = Assert.IsType<MenuFlyout>(sourceBox!.ContextFlyout)
                    .Items.OfType<MenuItem>().First(m => m.Name == "QuickSourceNuancesItem");
                var quickOutputNuances = Assert.IsType<MenuFlyout>(outputBox!.ContextFlyout)
                    .Items.OfType<MenuItem>().First(m => m.Name == "QuickOutputNuancesItem");

                Assert.Equal(expectedGesture, quickSourceNuances.InputGesture);
                Assert.Equal(expectedGesture, quickOutputNuances.InputGesture);
            }
            finally
            {
                quickWin.Close();
            }
        });
    }

    #endregion

    #region Test Doubles

    sealed class CountingMacOsPermissionProbe : IMacOsPermissionProbe
    {
        public bool IsMacOs => true;
        public bool IsPackagedAppBundle => true;
        public bool HasMicrophoneUsageDescription => true;
        public bool AccessibilityTrusted { get; set; }
        public bool InputMonitoringGranted { get; set; }
        public int MicrophoneAuthStatus { get; set; }
        public int KeychainStatus { get; set; }

        public int AccessibilityChecks { get; private set; }
        public int InputMonitoringChecks { get; private set; }
        public int MicrophoneChecks { get; private set; }
        public int KeychainChecks { get; private set; }

        public bool IsAccessibilityTrusted()
        {
            AccessibilityChecks++;
            return AccessibilityTrusted;
        }

        public void RequestAccessibilityPrompt() { }

        public bool IsInputMonitoringGranted()
        {
            InputMonitoringChecks++;
            return InputMonitoringGranted;
        }

        public bool RequestInputMonitoringAccess() => InputMonitoringGranted;

        public int GetMicrophoneAuthorizationStatus()
        {
            MicrophoneChecks++;
            return MicrophoneAuthStatus;
        }

        public Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct = default) => Task.FromResult(false);

        public int ProbeKeychainAccessStatus()
        {
            KeychainChecks++;
            return KeychainStatus;
        }

        public bool OpenPrivacySettings(MacOsPermissionKind kind) => true;
    }

    sealed class MalformedLengthKeychainBackend(byte[] rawItem) : IMacOsKeychainBackend
    {
        const int ErrSecSuccess = 0;
        const int ErrSecDecode = -26275;
        const int ErrSecItemNotFound = -25300;

        public int ProbeStatus() =>
            rawItem.Length == NativeMacOsKeychainBackend.MasterKeyBytes ? ErrSecSuccess : ErrSecDecode;

        public bool IsAvailable
        {
            get
            {
                var status = ProbeStatus();
                return status is ErrSecSuccess or ErrSecItemNotFound;
            }
        }

        public byte[]? TryGetMasterKey() =>
            rawItem.Length == NativeMacOsKeychainBackend.MasterKeyBytes ? (byte[])rawItem.Clone() : null;

        public byte[]? GetOrCreateMasterKey() => TryGetMasterKey();
    }

    sealed class DirectReturnKeychainBackend(byte[] rawItem) : IMacOsKeychainBackend
    {
        public bool IsAvailable => true;
        public int ProbeStatus() => 0;
        public byte[]? TryGetMasterKey() => (byte[])rawItem.Clone();
        public byte[]? GetOrCreateMasterKey() => (byte[])rawItem.Clone();
    }

    sealed class RacingDuplicateItemKeychainBackend(int? raceParticipants = null) : IMacOsKeychainBackend, IDisposable
    {
        readonly Lock storeLock = new();
        readonly Barrier? raceBarrier = raceParticipants is > 1 ? new Barrier(raceParticipants.Value) : null;
        byte[]? storedKey;

        public int DuplicateCollisionCount { get; private set; }
        public bool IsAvailable => true;
        public int ProbeStatus() => storedKey is null ? -25300 : 0;

        public byte[]? TryGetMasterKey()
        {
            lock (storeLock)
                return storedKey is null ? null : (byte[])storedKey.Clone();
        }

        public byte[]? GetOrCreateMasterKey()
        {
            var existing = TryGetMasterKey();
            if (existing is not null)
                return existing;

            // Mirror NativeMacOsKeychainBackend: generate local candidate outside lock, then align all racing
            // threads before SecItemAdd so concurrent callers observe errSecDuplicateItem (-25299) and re-read winner.
            var candidate = RandomNumberGenerator.GetBytes(NativeMacOsKeychainBackend.MasterKeyBytes);
            if (raceBarrier is not null && !raceBarrier.SignalAndWait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Timed out waiting for concurrent Keychain initialization threads at barrier.");

            int addStatus;
            lock (storeLock)
            {
                if (storedKey is null)
                {
                    storedKey = (byte[])candidate.Clone();
                    addStatus = 0; // errSecSuccess
                }
                else
                {
                    DuplicateCollisionCount++;
                    addStatus = -25299; // errSecDuplicateItem
                }
            }

            if (addStatus == 0)
                return candidate;

            CryptographicOperations.ZeroMemory(candidate);
            return TryGetMasterKey();
        }

        public void Dispose() => raceBarrier?.Dispose();
    }

    sealed class FixedTranslationProvider : StubTranslationProvider
    {
        public override async IAsyncEnumerable<string> TranslateAsync(
            string text,
            string from,
            string to,
            TranslationOptions options,
            QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null,
            Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return "ok";
        }
    }

    sealed class NoOpRecorder : IAudioRecorder
    {
        public bool IsRecording => false;
        public double Level => 0;
        public event Action<AudioStopReason, Exception?>? RecordingStopped { add { } remove { } }
        public void Start() { }
        public byte[] Stop() => [];
        public void Dispose() { }
    }

    sealed class NoOpSpeechProvider : ISpeechProvider
    {
        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("");

        public Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct) =>
            Task.FromResult((Array.Empty<byte>(), "audio/wav", 0.0));
    }

    sealed class StaticMicPermissionService(MacOsPermissionStatus micStatus) : IMacOsPermissionService
    {
        public event Action<MacOsPermissionSnapshot>? SnapshotChanged { add { } remove { } }
        public MacOsPermissionSnapshot GetSnapshot() => new(
            Check(MacOsPermissionKind.Accessibility),
            Check(MacOsPermissionKind.InputMonitoring),
            micStatus,
            Check(MacOsPermissionKind.Keychain),
            IsPackagedBundle: true,
            HasMicUsageDescription: true);

        public MacOsPermissionStatus Check(MacOsPermissionKind kind) =>
            kind == MacOsPermissionKind.Microphone
                ? micStatus
                : new MacOsPermissionStatus(kind, MacOsPermissionState.Granted, false, true);

        public Task<MacOsPermissionStatus> RequestAsync(MacOsPermissionKind kind, CancellationToken ct = default) =>
            Task.FromResult(Check(kind));

        public bool OpenSystemSettings(MacOsPermissionKind kind) => true;
    }

    static Screen CreateTestScreen(double scaling, PixelRect bounds, PixelRect workingArea, bool isPrimary)
    {
        var screen = (Screen)Activator.CreateInstance(
            typeof(PlatformScreen),
            new PlatformHandle(IntPtr.Zero, "test-display"))!;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(Screen).GetProperty(nameof(Screen.Scaling), flags)!.SetValue(screen, scaling);
        typeof(Screen).GetProperty(nameof(Screen.Bounds), flags)!.SetValue(screen, bounds);
        typeof(Screen).GetProperty(nameof(Screen.WorkingArea), flags)!.SetValue(screen, workingArea);
        typeof(Screen).GetProperty(nameof(Screen.IsPrimary), flags)!.SetValue(screen, isPrimary);
        return screen;
    }

    #endregion
}
