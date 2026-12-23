using System.Buffers.Binary;
using System.Text;
using HammerMcp.Core.Source2;

namespace HammerMcp.Tests;

public class ToolMessagesTests
{
    /// <summary>Header as CS2 creates it: size 0x100004, version 1, client 0, capacity 0x100000, used 0x20, count 0.</summary>
    private static byte[] Block(int version = 1, ulong used = 0x20)
    {
        var b = new byte[0x100004];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 0x100004);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), version);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(12), 0x100000);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(20), used);
        return b;
    }

    [Fact]
    public void AppendsMessagesOneAfterAnother()
    {
        var b = Block();
        ToolMessages.Append(b, "first");
        ToolMessages.Append(b, "second!");

        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(8)));
        Assert.Equal(0x20UL + 16 + 6 + 16 + 8, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(20)));
        Assert.Equal(2UL, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(28)));
        var second = b.AsSpan(4 + 0x20 + 16 + 6);
        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(second));
        Assert.Equal(8UL, BinaryPrimitives.ReadUInt64LittleEndian(second[8..]));
        Assert.Equal("second!\0", Encoding.UTF8.GetString(second.Slice(16, 8)));
    }

    [Theory]
    [InlineData(2, 0x20)]
    [InlineData(1, 0)]
    [InlineData(1, 0x100001)]
    [InlineData(1, 0xFFFFF)]
    public void RefusesAnUnknownOrFullChannel(int version, ulong used)
    {
        var b = Block(version, used);
        var before = b.ToArray();
        Assert.Throws<InvalidDataException>(() => ToolMessages.Append(b, "text"));
        Assert.Equal(before, b);
    }

    [Fact]
    public void QuotesTextAndRejectsControlCharacters()
    {
        Assert.Contains("_data = \"maps/a\\\"b.vmap\"", ToolMessages.OpenAsset("maps/a\"b.vmap"));
        Assert.Contains("reveal_hammer_id = \"18\"", ToolMessages.RevealHammerId(18, "maps/a.vmap"));
        Assert.Throws<ArgumentException>(() => ToolMessages.OpenAsset("maps/a.vmap\n}"));
    }

    [Theory]
    [InlineData(@"B:\x\content\csgo_addons\my\maps\sub\a.vmap", "maps/sub/a.vmap")]
    [InlineData(@"B:\x\content\csgo_addons\my\maps\a.vmf", null)]
    [InlineData(@"B:\x\a.vmap", null)]
    public void AssetNameIsRelativeToTheAddon(string path, string? expected) =>
        Assert.Equal(expected, ToolMessages.AssetName(path));
}
