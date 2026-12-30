using FluentAssertions;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;

namespace Ophi.Api.Tests.Integration;

public class OpenApiDocumentTests(OphiWebApplicationFactory factory) : IClassFixture<OphiWebApplicationFactory>
{
    [Fact]
    public async Task OpenApi_WithNestedRecordsOfTheSameName_DocumentsEachBody()
    {
        using var client = factory.CreateClient();
        var provider = factory.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");

        var document = await provider.GetOpenApiDocumentAsync(TestContext.Current.CancellationToken);

        var schemas = document.Components!.Schemas!;
        schemas.Keys.Should().Contain(["AddProductRequest", "CreateTagRequest", "AddProductResponse"]);
        schemas["AddProductRequest"].Properties!.Keys.Should().Contain("url");
        schemas["CreateTagRequest"].Properties!.Keys.Should().Contain("color").And.NotContain("url");
        schemas.Keys.Should().NotContain(["Request", "Response", "Command"]);
    }
}
