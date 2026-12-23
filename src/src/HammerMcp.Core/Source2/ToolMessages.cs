using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Text;

namespace HammerMcp.Core.Source2;

/// <summary>
/// Source 2 tools message channel (VToolMessage): a named shared memory block and mutex that the game itself creates in
/// -tools mode and polls every tools frame. Nothing is injected. Little endian; H = mapping + 4:
/// mapping+0 u32 mapping size; H+0 i32 version (1); H+4 i32 newest client version; H+8 u64 capacity; H+16 u64 used bytes
/// from H (starts at 0x20); H+24 u64 message count; then per message u64 index, u64 size and one KV3 text document,
/// zero-terminated (the game copies "size" bytes and then looks for the end of the text itself).
/// The game takes all messages and resets the header. There is no reply: read the console (VConsole) for the outcome.
/// </summary>
public static class ToolMessages
{
    public const int Version = 1;
    public const int HeaderEnd = 0x20;
    private const string MappingName = "ValveSMMem:VToolMessage";
    private const string MutexName = "ValveSMMut:VToolMessage";
    private const string Kv3Header =
        "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->\n";

    /// <summary>Opens an asset in its editor; a .vmap ("maps/x.vmap", relative to the addon) opens in Hammer.</summary>
    public static string OpenAsset(string asset) =>
        $"{Kv3Header}{{\n\t_message = \"open_asset\"\n\t_data = {Quote(asset)}\n}}\n";

    /// <summary>Selects the object with this node id in Hammer and shows it; the map must be named or the game raises an error window.</summary>
    public static string RevealHammerId(int id, string map) =>
        $"{Kv3Header}{{\n\t_message = \"tool_request\"\n\ttool_name = \"hammer\"\n\t_data =\n\t{{\n\t\treveal_hammer_id = \"{id}\"\n\t\tmap_name = {Quote(map)}\n\t}}\n}}\n";

    private static string Quote(string s) =>
        s.Any(char.IsControl)
            ? throw new ArgumentException("control characters are not allowed")
            : "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Appends one document to the mapped block. The mutex must be held.</summary>
    public static void Append(Span<byte> mapping, string document)
    {
        var doc = Encoding.UTF8.GetBytes(document + "\0");
        var h = mapping[4..];
        var version = BinaryPrimitives.ReadInt32LittleEndian(h);
        if (version != Version)
            throw new InvalidDataException($"tools channel version {version}, expected {Version}");
        var capacity = BinaryPrimitives.ReadUInt64LittleEndian(h[8..]);
        var used = BinaryPrimitives.ReadUInt64LittleEndian(h[16..]);
        var count = BinaryPrimitives.ReadUInt64LittleEndian(h[24..]);
        if (capacity > (ulong)h.Length || used < HeaderEnd || used > capacity)
            throw new InvalidDataException("unexpected tools channel header");
        if (capacity - used < (ulong)doc.Length + 16)
            throw new InvalidDataException("the tools channel is full");
        var at = h[(int)used..];
        BinaryPrimitives.WriteUInt64LittleEndian(at, count);
        BinaryPrimitives.WriteUInt64LittleEndian(at[8..], (ulong)doc.Length);
        doc.CopyTo(at[16..]);
        BinaryPrimitives.WriteInt32LittleEndian(h[4..], Math.Max(BinaryPrimitives.ReadInt32LittleEndian(h[4..]), Version));
        BinaryPrimitives.WriteUInt64LittleEndian(h[16..], used + 16 + (ulong)doc.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(h[24..], count + 1);
    }

    /// <summary>
    /// Sends one document and waits until the game takes it. Null = taken; otherwise what went wrong. The channel is one
    /// per Windows session, so the caller must make sure only one Source 2 game runs in tools mode.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? Send(string document, TimeSpan timeout)
    {
        try
        {
            using var mutex = Mutex.OpenExisting(MutexName);
            using var file = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
            using var view = file.CreateViewAccessor();
            var size = view.ReadUInt32(0);
            if (size < 4 + HeaderEnd || size > view.Capacity)
                return "unexpected tools channel size";
            if (!Locked(mutex, () =>
                {
                    var block = new byte[size];
                    view.ReadArray(0, block, 0, block.Length);
                    Append(block, document);
                    view.WriteArray(0, block, 0, block.Length);
                }))
                return "the tools channel is busy";
            for (var end = DateTime.UtcNow + timeout; DateTime.UtcNow < end;)
            {
                Thread.Sleep(50);
                ulong left = 1;
                if (Locked(mutex, () => left = view.ReadUInt64(4 + 24)) && left == 0)
                    return null;
            }
            return "the game has not taken the message yet: it is loading, or a message window is open in it. The message stays queued and runs later - do not send it again";
        }
        catch (Exception e) when (e is WaitHandleCannotBeOpenedException or FileNotFoundException)
        {
            return "no tools channel: the game must run in Workshop Tools mode (-tools)";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return e.Message;
        }
    }

    private static bool Locked(Mutex mutex, Action action)
    {
        try
        {
            if (!mutex.WaitOne(2000))
                return false;
        }
        catch (AbandonedMutexException)
        {
            // the previous owner died; the mutex is ours now
        }
        try
        {
            action();
            return true;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>"maps/sub/x.vmap" for a full path inside a content tree (".../maps/sub/x.vmap"); null if it is not a .vmap under maps.</summary>
    public static string? AssetName(string mapPath)
    {
        var path = mapPath.Replace('\\', '/');
        var at = path.IndexOf("/maps/", StringComparison.OrdinalIgnoreCase);
        return at >= 0 && path.EndsWith(".vmap", StringComparison.OrdinalIgnoreCase) ? path[(at + 1)..] : null;
    }
}
