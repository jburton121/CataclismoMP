using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using BepInEx.Logging;
using DigitalSun.Castle;
using FoW;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace CataclismoMP;

internal static class SkirmishFog
{
    internal static bool HasReceivedSnapshot => receivedRevision > 0;
    internal static int SentRevision => sentRevision;
    internal static int ReceivedRevision => receivedRevision;

    internal const int MaxPacketBytes = 512 * 1024;
    private const int HeaderBytes = 48;

    private static readonly Dictionary<IntPtr, byte> enemyFog = new();
    private static ManualLogSource log;
    private static FogOfWar fog;
    private static bool controlsGuestFog, savedUpdateUnits, savedAutomaticUpdates;
    private static byte[] published, packet, decoded;
    private static Layout publishedLayout;
    private static int sentRevision, acknowledged, receivedRevision, pendingAck, packetLength;
    private static double nextSample, nextResend, nextAck;
    private static double nextHostTrace, nextGuestTrace;
    private static bool warned;

    private readonly record struct Layout(int Width, int Height, int Size, int X, int Z, int Plane, int Team)
    {
        internal static Layout Read(FogOfWar fog) => new(fog.mapResolution.x, fog.mapResolution.y,
            BitConverter.SingleToInt32Bits(fog.mapSize), BitConverter.SingleToInt32Bits(fog.mapOffset.x),
            BitConverter.SingleToInt32Bits(fog.mapOffset.y), (int)fog.plane, fog.team);

        internal int Cells => Width is >= 1 and <= 4096 && Height is >= 1 and <= 4096 ? Width * Height : 0;

        internal void Write(Span<byte> header)
        {
            BinaryPrimitives.WriteInt32LittleEndian(header, Width);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], Height);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], Size);
            BinaryPrimitives.WriteInt32LittleEndian(header[12..], X);
            BinaryPrimitives.WriteInt32LittleEndian(header[16..], Z);
            BinaryPrimitives.WriteInt32LittleEndian(header[20..], Plane);
            BinaryPrimitives.WriteInt32LittleEndian(header[24..], Team);
        }
    }

    internal static void Install(Harmony harmony, ManualLogSource logger)
    {
        log = logger;
        var array = typeof(Il2CppStructArray<byte>);
        Patch(typeof(FogOfWarDrawerSoftware), nameof(FogOfWarDrawerSoftware.Fade),
            [array, array, typeof(float), typeof(int)], typeof(void), nameof(AllowFogFade));
        Patch(typeof(FogOfWarEvents), "GetFogValue", [], typeof(byte), nameof(ReadEnemyFog));

        void Patch(Type owner, string method, Type[] parameters, Type result, string prefix)
        {
            var target = AccessTools.DeclaredMethod(owner, method, parameters);
            if (target == null || target.IsStatic || target.ReturnType != result)
                throw new MissingMethodException(owner.FullName, method);
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(SkirmishFog), prefix));
        }
    }

    internal static void BindGuest()
    {
        if (controlsGuestFog && fog != null)
            return;
        if (!FindFog())
            return;
        savedUpdateUnits = fog.updateUnits;
        savedAutomaticUpdates = fog.updateAutomatically;
        controlsGuestFog = true;
        fog.updateUnits = false;
        fog.updateAutomatically = true;
    }

    private static bool FindFog()
    {
        if (fog == null && UnityEngine.Object.FindFirstObjectByType<FogOfWarManager>() is { } manager && manager != null)
            fog = manager.GetFogOfWar();
        return fog != null;
    }

    // Keep the stock texture upload and render pipeline running with the received total buffer.
    private static bool AllowFogFade(FogOfWarDrawerSoftware __instance) =>
        !controlsGuestFog || fog == null || fog._drawer?.Pointer != __instance.Pointer;

    private static bool ReadEnemyFog(FogOfWarEvents __instance, ref byte __result)
    {
        if (!enemyFog.TryGetValue(__instance.Pointer, out var value))
            return true;
        __result = value;
        return false;
    }

    internal static void ApplyEnemyFog(FogOfWarEvents events, int value)
    {
        if (events == null || value < 0)
            return;
        enemyFog[events.Pointer] = (byte)value;
        try
        {
            if (events.currentFogOfWar != null)
                events.UpdateFog();
        }
        catch (Exception error)
        {
            Warn(error.Message);
        }
    }

    internal static void ForgetEnemy(FogOfWarEvents events)
    {
        if (events is not null)
            enemyFog.Remove(events.Pointer);
    }

    internal static void Tick(SteamLobby connection, string match, bool guest)
    {
        if (!connection.HasCompatiblePeer)
            return;
        var now = Time.realtimeSinceStartupAsDouble;
        try
        {
            if (guest)
            {
                BindGuest();
                if (pendingAck != 0 && now >= nextAck)
                    SendAck(connection, match);
                return;
            }

            if (!SkirmishSync.HostResynchronizing)
                SkirmishWorld.SendEnemyFog(now);
            if (now < nextSample || !FindFog())
                return;
            nextSample = now + 0.125d;
            if (acknowledged != sentRevision)
            {
                if (now >= nextResend)
                {
                    connection.SendFog(packet, packetLength);
                    nextResend = now + 2d;
                }
                return;
            }
            if (fog._fogValuesTotal is not { } nativeValues)
                return;
            var layout = Layout.Read(fog);
            if (layout.Cells == 0 || nativeValues.Length != layout.Cells)
                return;
            var values = nativeValues.AsSpan();
            if (layout == publishedLayout && published != null && values.SequenceEqual(published))
                return;
            packet ??= new byte[MaxPacketBytes];
            var revision = sentRevision + 1;
            if (!Encode(Guid.ParseExact(match, "N"), revision, layout, values, packet, out var length))
                throw new InvalidOperationException("The compressed fog map exceeds the transport limit.");
            if (!connection.SendFog(packet, length))
                return;
            packetLength = length;
            sentRevision = revision;
            nextResend = now + 2d;
            if (published?.Length != values.Length)
                published = new byte[values.Length];
            values.CopyTo(published);
            publishedLayout = layout;
            TraceMap("host", revision, layout, values, length, ref nextHostTrace);
        }
        catch (Exception error)
        {
            Warn(error.Message);
        }
    }

    internal static void Receive(SteamLobby connection, string match, byte[] bytes)
    {
        if (bytes.Length <= HeaderBytes || bytes.Length > MaxPacketBytes
            || new Guid(bytes.AsSpan(0, 16)) != Guid.ParseExact(match, "N"))
            return;
        var revision = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16));
        if (revision < receivedRevision || revision <= 0)
            return;
        if (revision == receivedRevision)
        {
            pendingAck = revision;
            SendAck(connection, match);
            return;
        }
        try
        {
            BindGuest();
            if (!controlsGuestFog || fog == null || fog._fogValuesTotal is not { } nativeValues)
                return;
            var layout = Layout.Read(fog);
            Span<byte> expected = stackalloc byte[HeaderBytes - 20];
            layout.Write(expected);
            if (layout.Cells == 0 || nativeValues.Length != layout.Cells
                || !bytes.AsSpan(20, expected.Length).SequenceEqual(expected))
                throw new InvalidDataException("Host and guest fog grids differ.");
            if (decoded?.Length != layout.Cells)
                decoded = new byte[layout.Cells];
            if (!Decode(bytes.AsSpan(HeaderBytes), decoded))
                throw new InvalidDataException("Invalid compressed fog map.");
            decoded.CopyTo(nativeValues.AsSpan());
            TraceMap("guest", revision, layout, decoded, bytes.Length, ref nextGuestTrace);
            receivedRevision = pendingAck = revision;
            SendAck(connection, match);
        }
        catch (Exception error)
        {
            Warn(error.Message);
        }
    }

    private static void SendAck(SteamLobby connection, string match)
    {
        nextAck = Time.realtimeSinceStartupAsDouble + 0.125d;
        if (connection.Send(FormattableString.Invariant($"match fog-ok {match} {pendingAck}")))
            pendingAck = 0;
    }

    internal static void Acknowledge(int revision)
    {
        if (revision == sentRevision)
            acknowledged = revision;
    }

    private static bool Encode(Guid match, int revision, Layout layout, ReadOnlySpan<byte> values, Span<byte> bytes, out int length)
    {
        match.TryWriteBytes(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[16..], revision);
        layout.Write(bytes[20..]);
        var success = BrotliEncoder.TryCompress(values, bytes[HeaderBytes..], out var compressed, quality: 1, window: 22);
        length = HeaderBytes + compressed;
        return success;
    }

    private static bool Decode(ReadOnlySpan<byte> compressed, Span<byte> values)
    {
        using var decoder = new BrotliDecoder();
        return decoder.Decompress(compressed, values, out var read, out var written) == OperationStatus.Done
            && read == compressed.Length && written == values.Length;
    }

    private static void Warn(string message)
    {
        if (warned)
            return;
        warned = true;
        log.LogWarning($"Co-op fog sync: {message}");
    }

    private static void TraceMap(string role, int revision, Layout layout, ReadOnlySpan<byte> values, int length, ref double nextTrace)
    {
        var now = Time.realtimeSinceStartupAsDouble;
        if (revision != 1 && (!GameHooks.TraceGameplay || now < nextTrace))
            return;
        nextTrace = now + 1d;
        var hash = Convert.ToHexString(SHA256.HashData(values).AsSpan(0, 6));
        log.LogInfo($"Co-op {role} fog rev={revision} grid={layout.Width}x{layout.Height} hash={hash} bytes={length}.");
    }

    internal static void Clear()
    {
        // The level's native object may already have been destroyed.
        if (controlsGuestFog && fog != null)
        {
            fog.updateUnits = savedUpdateUnits;
            fog.updateAutomatically = savedAutomaticUpdates;
        }
        controlsGuestFog = warned = false;
        fog = null;
        published = packet = decoded = null;
        publishedLayout = default;
        sentRevision = acknowledged = receivedRevision = pendingAck = packetLength = 0;
        nextSample = nextResend = nextAck = nextHostTrace = nextGuestTrace = 0;
        enemyFog.Clear();
    }
}
