using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Ophi.Api.Features.Account;
using Ophi.Domain.Entities;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Api.Tests.Integration;

[Trait("Category", "Integration")]
public class BackupFileEndpointsTests : IsolatedIntegrationTest, IClassFixture<OphiWebApplicationFactory>
{
    public BackupFileEndpointsTests(OphiWebApplicationFactory factory) : base(factory) { }

    private const string Empty =
        """{"format":"ophi-backup","version":1,"settings":{},"tags":[],"comparisonGroups":[],"stores":[],"products":[]}""";

    private async Task<HttpClient> ClientAsync()
    {
        var client = Factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/register",
            new { email = $"{Guid.NewGuid():N}@example.com", password = "TestPass123!x", name = "Backup" },
            TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return client;
    }

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] file)
    {
        var content = new MultipartFormDataContent { { new ByteArrayContent(file), "file", "backup.json" } };
        return client.PostAsync("/api/v1/account/backup", content, TestContext.Current.CancellationToken);
    }

    private static byte[] Gzip(string head, long padding = 0, string tail = "")
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        {
            gzip.Write(Encoding.UTF8.GetBytes(head));
            var spaces = new byte[1 << 20];
            Array.Fill(spaces, (byte)' ');
            for (var left = padding; left > 0; left -= spaces.Length)
                gzip.Write(spaces, 0, (int)Math.Min(left, spaces.Length));
            gzip.Write(Encoding.UTF8.GetBytes(tail));
        }
        return output.ToArray();
    }

    [Fact]
    public async Task ImportBackup_GzippedFile_IsRestored()
    {
        using var client = await ClientAsync();

        var response = await UploadAsync(client, Gzip(Empty));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ImportBackup_GzipThatUnpacksOverTheCap_Returns413()
    {
        using var client = await ClientAsync();

        var response = await UploadAsync(client, Gzip("{", ImportBackup.MaxDecompressedBytes, "}"));

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task ImportBackup_DamagedGzip_Returns400()
    {
        using var client = await ClientAsync();

        var response = await UploadAsync(client, [0x1F, 0x8B, 1, 2, 3, 4, 5]);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ExportBackup_SmallAccount_IsPlainUnindentedJson()
    {
        using var client = await ClientAsync();

        var response = await client.GetAsync("/api/v1/account/backup", TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.Content.Headers.ContentDisposition!.FileName.Should().EndWith(".json");
        text.Should().StartWith("{\"format\"").And.NotContain("\n");
    }

    [Fact]
    public async Task ExportBackup_LargerThanTheImportCap_IsGzippedAndRestores()
    {
        using var client = await ClientAsync();
        var me = await client.GetFromJsonAsync<Dictionary<string, object>>("/api/v1/auth/me", TestContext.Current.CancellationToken);
        var userId = Guid.Parse(me!["id"].ToString()!);
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
            var fields = Enumerable.Range(0, 50).Select(i => new CustomField($"f{i}", new string('v', 1000))).ToList();
            for (var i = 0; i < 540; i++)
                db.Products.Add(new Product { Id = Guid.NewGuid(), UserId = userId, Name = $"P{i}", CustomFields = [.. fields.Select(f => new CustomField(f.Name, f.Value))] });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var response = await client.GetAsync("/api/v1/account/backup", TestContext.Current.CancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);

        response.Content.Headers.ContentDisposition!.FileName.Should().EndWith(".json.gz");
        bytes.Should().StartWith(new byte[] { 0x1F, 0x8B });
        (await UploadAsync(client, bytes)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
