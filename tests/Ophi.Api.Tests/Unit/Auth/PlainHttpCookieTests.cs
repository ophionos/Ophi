using FluentAssertions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Ophi.Api.Common.Startup;

namespace Ophi.Api.Tests.Unit.Auth;

public class PlainHttpCookieTests
{
    [Theory]
    [InlineData("http://nas:3000", CookieSecurePolicy.SameAsRequest)]
    [InlineData("https://ophi.example.com, http://192.168.1.5:3000", CookieSecurePolicy.SameAsRequest)]
    [InlineData("https://ophi.example.com", CookieSecurePolicy.Always)]
    [InlineData("http://localhost:3000", CookieSecurePolicy.Always)]
    [InlineData("http://127.0.0.1:3000", CookieSecurePolicy.Always)]
    [InlineData(null, CookieSecurePolicy.Always)]
    public void AddOphiAuth_InProduction_RelaxesTheCookieOnlyForAnHttpAppUrl(string? appUrl, CookieSecurePolicy expected)
    {
        var directory = Directory.CreateTempSubdirectory("ophi-cookie-");
        try
        {
            var env = new Mock<IWebHostEnvironment>();
            env.SetupGet(e => e.EnvironmentName).Returns("Production");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["APP_URL"] = appUrl,
                ["DATABASE_PATH"] = Path.Combine(directory.FullName, "ophi.db")
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();

            services.AddOphiAuth(env.Object, configuration);

            services.BuildServiceProvider().GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(CookieAuthenticationDefaults.AuthenticationScheme).Cookie.SecurePolicy.Should().Be(expected);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
