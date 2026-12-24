// Copyright (C) 2015-2026 The Neo Project.
//
// ForwardedHeadersRateLimitingTests.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Microsoft.Extensions.Hosting;
using System.Security.Claims;

namespace Neo.Plugins.RestServer.Tests;

[TestClass]
public class ForwardedHeadersRateLimitingTests
{
    [TestMethod]
    public async Task TrustedForwardedClients_UseSeparateAnonymousPartitions()
    {
        using var server = CreateServer(
            IPAddress.Parse("192.0.2.10"),
            IPAddress.Parse("192.0.2.10"));
        using var client = server.CreateClient();

        var firstPartition = await GetPartitionKey(client, "198.51.100.1");
        var secondPartition = await GetPartitionKey(client, "198.51.100.2");

        Assert.AreEqual("ip:198.51.100.1", firstPartition);
        Assert.AreEqual("ip:198.51.100.2", secondPartition);
        Assert.AreNotEqual(firstPartition, secondPartition);
    }

    [TestMethod]
    public async Task UntrustedClient_CannotSpoofAnonymousPartition()
    {
        using var server = CreateServer(
            IPAddress.Parse("192.0.2.11"),
            IPAddress.Parse("192.0.2.10"));
        using var client = server.CreateClient();

        var partition = await GetPartitionKey(client, "198.51.100.1");

        Assert.AreEqual("ip:192.0.2.11", partition);
    }

    [TestMethod]
    public void AuthenticationDoesNotChangeClientPartition()
    {
        var anonymousContext = new DefaultHttpContext();
        anonymousContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.1");

        var authenticatedContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "rest-user")],
                "Basic"))
        };
        authenticatedContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.1");

        Assert.AreEqual("ip:198.51.100.1", RestWebServer.GetRateLimitPartitionKey(anonymousContext));
        Assert.AreEqual("ip:198.51.100.1", RestWebServer.GetRateLimitPartitionKey(authenticatedContext));
    }

    [TestMethod]
    public void IPv4MappedAddress_UsesCanonicalAnonymousPartition()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:198.51.100.1");

        Assert.AreEqual("ip:198.51.100.1", RestWebServer.GetRateLimitPartitionKey(context));
    }

    [TestMethod]
    public async Task TrustedProxy_EnforcesOnePermitPerForwardedClient()
    {
        var proxy = IPAddress.Parse("192.0.2.10");
        using var server = CreateServer(proxy, proxy, enableRateLimiting: true);
        using var client = server.CreateClient();

        async Task<HttpStatusCode> SendAsync(string address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Add("X-Forwarded-For", address);
            using var response = await client.SendAsync(request, CancellationToken.None);
            return response.StatusCode;
        }

        Assert.AreEqual(HttpStatusCode.OK, await SendAsync("198.51.100.1"));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, await SendAsync("198.51.100.1"));
        Assert.AreEqual(HttpStatusCode.OK, await SendAsync("198.51.100.2"));
    }

    private static TestServer CreateServer(IPAddress remoteAddress, IPAddress trustedProxy, bool enableRateLimiting = false)
    {
        var settings = new RestServerSettings
        {
            EnableForwardedHeaders = true,
            EnableRateLimiting = enableRateLimiting,
            RateLimitPermitLimit = 1,
            RateLimitWindowSeconds = 60,
            RateLimitQueueLimit = 0,
            TrustedProxies = [trustedProxy],
            JsonSerializerSettings = RestServerSettings.Default.JsonSerializerSettings
        };
        var host = new HostBuilder().ConfigureWebHost(builder =>
            builder.UseTestServer().ConfigureServices(services => RestWebServer.AddRateLimiter(services, settings)).Configure(app =>
            {
                app.Use(next => context =>
                {
                    context.Connection.RemoteIpAddress = remoteAddress;
                    return next(context);
                });
                RestWebServer.UseRequestPipeline(app, settings);
                app.Run(context => context.Response.WriteAsync(RestWebServer.GetRateLimitPartitionKey(context)));
            })).Build();

        host.Start();
        return host.GetTestServer();
    }

    private static async Task<string> GetPartitionKey(HttpClient client, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request, CancellationToken.None);
        return await response.Content.ReadAsStringAsync(CancellationToken.None);
    }
}
