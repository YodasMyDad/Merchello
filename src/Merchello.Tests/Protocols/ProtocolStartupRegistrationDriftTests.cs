using System.Text.RegularExpressions;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

public class ProtocolStartupRegistrationDriftTests
{
    [Fact]
    public void Startup_ShouldRegisterUcpSigningKeyRotationJob()
    {
        var startupText = StartupSourceReader.ReadAllRegistrationSources();

        var hostedServiceRegistrationPattern = new Regex(
            @"AddHostedService<\s*UcpSigningKeyRotationJob\s*>",
            RegexOptions.Compiled);

        hostedServiceRegistrationPattern.IsMatch(startupText).ShouldBeTrue(
            "Startup must register UcpSigningKeyRotationJob so SigningKeyRotationDays is enforced at runtime.");
    }
}
