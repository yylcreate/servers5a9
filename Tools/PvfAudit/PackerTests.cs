using System.Text.Json;
using PvfLib;
using PvfLib.Tests;

internal static class PackerTests
{
    public static void Run(string output)
    {
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("测试输出已存在");
        byte[] original = ArchiveFixture.Tokens(new(0, 11), new(0, 22), new(0, 33));
        byte[] sibling = ArchiveFixture.Tokens(new PvfToken(0, 99));
        byte[] fixture = ArchiveFixture.Create(true, ("main.stk", 1, original), ("alias.stk", 1, original),
            ("tail.stk", 1, original), ("empty.stk", 1, original), ("sibling.stk", 1, sibling));
        foreach (var (index, start, length) in new[] { (1, 0, 10), (2, 5, 10), (3, 10, 0) })
        {
            ArchiveFixture.Put(fixture, 48 + index * 24 + 8, 0);
            ArchiveFixture.Put(fixture, 48 + index * 24 + 12, start);
            ArchiveFixture.Put(fixture, 48 + index * 24 + 16, length);
        }
        byte[] changed = ArchiveFixture.Tokens(new(0, 44), new(0, 55), new(0, 66), new(0, 77));
        var packer = new ProtectedPacker(fixture);
        byte[] packed = packer.Repack(new Dictionary<string, byte[]> { ["main.stk"] = changed }, packer.Wide);
        using var archive = PvfArchive.OpenBytes(packed);
        void Equal(string path, byte[] expected)
        {
            if (!archive.ReadRaw(path).AsSpan().SequenceEqual(expected)) throw new InvalidDataException("共享正文保持失败: " + path);
        }
        Equal("main.stk", changed); Equal("alias.stk", original[..10]); Equal("tail.stk", original[5..15]);
        Equal("empty.stk", []); Equal("sibling.stk", sibling);
        if (packer.SplitOverlappingEntries != 2 || packer.VerifyPreservation(new(packed), ["main.stk"]) != 1)
            throw new InvalidDataException("共享正文或无关组保持不符");
        Directory.CreateDirectory(output);
        File.WriteAllBytes(Path.Combine(output, "overlap.before.pvf"), fixture);
        File.WriteAllBytes(Path.Combine(output, "overlap.after.pvf"), packed);
        File.WriteAllText(Path.Combine(output, "results.json"), JsonSerializer.Serialize(new { passed = true,
            cases = new[] { "changed-entry-growth", "shared-prefix-preserved", "partial-overlap-preserved", "zero-length-entry", "unrelated-group-preserved" } }));
        Console.WriteLine("PASS_PACKER_SELFTEST cases=5");
    }
}
