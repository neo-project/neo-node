// Copyright (C) 2015-2026 The Neo Project.
//
// HostFilteringTests.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Microsoft.Extensions.Hosting;

namespace Neo.Plugins.RestServer.Tests;

[TestClass]
public class HostFilteringTests
{
    [TestMethod]
    [DataRow("attacker.example:10339")]
    [DataRow("localhost.attacker.example:10339")]
    [DataRow("127.0.0.1.attacker.example:10339")]
    public async Task HostFiltering_RejectsUnrecognizedHost(string requestHost)
    {
        using var host = CreateHost();
        using var client = host.GetTestServer().CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = requestHost;

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task HostFiltering_RejectsEmptyHost()
    {
        using var host = CreateHost();

        var result = await host.GetTestServer().SendAsync(
            context => context.Request.Host = new HostString(string.Empty), CancellationToken.None);

        Assert.AreEqual(StatusCodes.Status400BadRequest, result.Response.StatusCode);
    }

    [TestMethod]
    [DataRow("localhost:10339")]
    [DataRow("127.0.0.1:10339")]
    [DataRow("[::1]:10339")]
    public async Task HostFiltering_AllowsLoopbackHostsWithPorts(string requestHost)
    {
        using var host = CreateHost();
        using var client = host.GetTestServer().CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = requestHost;

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
    }

    [TestMethod]
    public async Task HostFiltering_AllowsConfiguredHostWithPort()
    {
        using var host = CreateHost(["node.example.com"]);
        using var client = host.GetTestServer().CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = "node.example.com:10339";

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static IHost CreateHost(string[]? allowedHosts = null)
    {
        return new HostBuilder()
            .ConfigureWebHost(builder => builder
                .UseTestServer()
                .ConfigureServices(services =>
                    RestWebServer.AddHostFiltering(services, allowedHosts ?? RestServerSettings.Default.AllowedHosts))
                .Configure(app =>
                {
                    app.UseHostFiltering();
                    app.Run(context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status204NoContent;
                        return Task.CompletedTask;
                    });
                }))
            .Start();
    }
}
