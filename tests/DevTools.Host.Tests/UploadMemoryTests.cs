#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>Runs alone, since the memory it reads is the whole process's.</summary>
[CollectionDefinition(nameof(UploadMemory), DisableParallelization = true)]
[Collection(nameof(UploadMemory))]
public class UploadMemory
{
    [Fact(Timeout = 60000)]
    public async Task MemoryDoesNotGrowWithTheFile()
    {
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "large.bin");
        using (var file = File.Create(path)) { file.SetLength(200_000_000); }
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await LocalFile.ReadAsync(path, null, default);
        Assert.True(GC.GetTotalAllocatedBytes(precise: true) - before < 20_000_000, "Hashing allocates with the size of the file.");
        using var body = new UploadBody(path, new("large.bin", 200_000_000, "application/octet-stream", new string('0', 64)), null);
        before = GC.GetTotalAllocatedBytes(precise: true);
        await Assert.ThrowsAnyAsync<Exception>(() => body.CopyToAsync(Stream.Null));
        Assert.True(body.Changed);
        Assert.True(GC.GetTotalAllocatedBytes(precise: true) - before < 20_000_000, "Sending allocates with the size of the file.");
    }
}
