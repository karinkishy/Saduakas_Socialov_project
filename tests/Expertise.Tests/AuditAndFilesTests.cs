using System.Text;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Expertise.Tests;

public class AuditChainTests
{
    [Fact]
    public async Task Untouched_chain_is_valid_and_tampering_is_detected()
    {
        var dbName = Guid.NewGuid().ToString();
        var org = Guid.NewGuid();

        await using (var db = TestDb.Create(dbName, org))
        {
            var audit = new AuditService(db, new FakeCurrentUser(org), TimeProvider.System);
            await audit.RecordAsync("Project.Create", "Project", "1");
            await audit.RecordAsync("Document.Upload", "FileVersion", "2", "sha256=abc");
            await audit.RecordAsync("Project.Submit", "Project", "1");

            var ok = await audit.VerifyChainAsync();
            Assert.True(ok.IsValid);
            Assert.Equal(3, ok.CheckedCount);
        }

        // «Злоумышленник» правит запись напрямую в БД, минуя сервис.
        await using (var db = TestDb.Create(dbName, org))
        {
            var second = await db.AuditEvents.OrderBy(e => e.Id).Skip(1).FirstAsync();
            second.Details = "sha256=подменено";
            await db.SaveChangesAsync();

            var audit = new AuditService(db, new FakeCurrentUser(org), TimeProvider.System);
            var result = await audit.VerifyChainAsync();
            Assert.False(result.IsValid);
            Assert.Equal(second.Id, result.BrokenEventId);
        }
    }
}

public class FileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "expertise-tests", Guid.NewGuid().ToString());

    private readonly FileValidator _validator = new(
        Options.Create(new FileStorageOptions { MaxFileSizeMb = 1 }), new EicarStubScanner());

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Same_content_gets_same_hash_and_is_stored_once()
    {
        var storage = new LocalFileStorage(_root);
        var a = await storage.SaveAsync(new MemoryStream("одинаковое"u8.ToArray()));
        var b = await storage.SaveAsync(new MemoryStream("одинаковое"u8.ToArray()));

        Assert.Equal(a.Sha256, b.Sha256);
        Assert.Equal(a.StoragePath, b.StoragePath);
        Assert.Equal(64, a.Sha256.Length);
    }

    [Theory]
    [InlineData("doc.pdf", "%PDF-1.4 ok", true)]
    [InlineData("doc.pdf", "это не pdf", false)]
    [InlineData("virus.exe", "MZ...", false)]
    [InlineData("note.txt", "X5O EICAR-STANDARD-ANTIVIRUS-TEST-FILE", false)]
    public async Task Validator_checks_format_signature_and_antivirus(string name, string content, bool expected)
    {
        var bytes = Encoding.ASCII.GetBytes(content);
        var result = await _validator.CheckAsync(name, bytes.Length, new MemoryStream(bytes));
        Assert.Equal(expected, result.IsValid);
    }

    [Fact]
    public async Task Validator_rejects_too_large_file()
    {
        var result = await _validator.CheckAsync("big.pdf", 2 * 1024 * 1024, new MemoryStream());
        Assert.False(result.IsValid);
    }
}
