using Moq;
using Ophi.Infrastructure.Email;

namespace Ophi.Infrastructure.Tests.Handlers;

internal static class ConfiguredEmail
{
    public static Mock<IEmailService> Mock()
    {
        var mock = new Mock<IEmailService>();
        mock.SetupGet(x => x.IsConfigured).Returns(true);
        return mock;
    }
}
