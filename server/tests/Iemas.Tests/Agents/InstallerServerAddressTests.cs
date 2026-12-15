using Iemas.Api.Controllers;
using Xunit;

namespace Iemas.Tests.Agents;

public class InstallerServerAddressTests
{
    [Theory]
    [InlineData("http://localhost:8191")]
    [InlineData("https://LOCALHOST:8443/")]
    [InlineData("http://127.0.0.1:8191")]
    [InlineData("http://[::1]:8191")]
    [InlineData("http://0.0.0.0:8191")]
    [InlineData("http://iemas.localhost")]
    public void An_address_that_only_means_this_PC_is_loopback(string url) => Assert.True(AgentInstallersController.IsLoopback(url));

    [Theory]
    [InlineData("http://172.16.2.68:8191")]
    [InlineData("https://iemas.sawo.com:8443")]
    [InlineData("")]
    [InlineData(null)]
    public void A_network_address_is_kept(string? url) => Assert.False(AgentInstallersController.IsLoopback(url));
}
