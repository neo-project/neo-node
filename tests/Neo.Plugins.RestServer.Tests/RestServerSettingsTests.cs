// Copyright (C) 2015-2026 The Neo Project.
//
// RestServerSettingsTests.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Microsoft.Extensions.Configuration;
using System.Net;

namespace Neo.Plugins.RestServer.Tests;

[TestClass]
public class RestServerSettingsTests
{
    [TestMethod]
    public void ShippedConfiguration_DisablesCorsByDefault()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "RestServer.json"))
            .Build();

        RestServerSettings.Load(configuration.GetSection("PluginConfiguration"));

        Assert.IsFalse(RestServerSettings.Current.EnableCors);
    }

    [TestMethod]
    public void ShippedConfiguration_AllowsOnlyLoopbackHosts()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "RestServer.json"))
            .Build();

        RestServerSettings.Load(configuration.GetSection("PluginConfiguration"));

        CollectionAssert.AreEquivalent(
            new[] { "localhost", "127.0.0.1", "[::1]" },
            RestServerSettings.Current.AllowedHosts);
    }

    [TestMethod]
    [DataRow("{}", "127.0.0.1")]
    [DataRow("{ \"Port\": 1234 }", "127.0.0.1")]
    [DataRow("{ \"BindAddress\": \"0.0.0.0\" }", "0.0.0.0")]
    public void Load_UsesDefaultAddressUnlessOverridden(string settingsJson, string expectedAddress)
    {
        var configuration = TestUtility.CreateConfigurationFromJson(settingsJson);
        RestServerSettings.Load(configuration.GetSection("PluginConfiguration"));
        Assert.AreEqual(IPAddress.Parse(expectedAddress), RestServerSettings.Current.BindAddress);
    }

    [TestMethod]
    public void Load_AcceptsSpecificAllowedHosts()
    {
        var configuration = TestUtility.CreateConfigurationFromJson(
            "{ \"AllowedHosts\": [\"node.example.com\"] }");

        RestServerSettings.Load(configuration.GetSection("PluginConfiguration"));

        CollectionAssert.AreEqual(
            new[] { "node.example.com" },
            RestServerSettings.Current.AllowedHosts);
    }

    [TestMethod]
    [DataRow("{ \"AllowedHosts\": [] }")]
    [DataRow("{ \"AllowedHosts\": [\"\"] }")]
    [DataRow("{ \"AllowedHosts\": [\"*\"] }")]
    [DataRow("{ \"AllowedHosts\": [\"0.0.0.0\"] }")]
    [DataRow("{ \"AllowedHosts\": [\"[::]\"] }")]
    [DataRow("{ \"AllowedHosts\": [\"localhost\", \"0.0.0.0\"] }")]
    public void Load_RejectsUnrestrictedAllowedHosts(string settingsJson)
    {
        var configuration = TestUtility.CreateConfigurationFromJson(settingsJson);

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RestServerSettings.Load(configuration.GetSection("PluginConfiguration")));
    }

    [TestMethod]
    [DataRow("{ \"EnableBasicAuthentication\": true }")]
    [DataRow("{ \"EnableBasicAuthentication\": true, \"RestUser\": \"user\", \"RestPass\": \"\" }")]
    [DataRow("{ \"EnableBasicAuthentication\": true, \"RestUser\": \"\", \"RestPass\": \"password\" }")]
    [DataRow("{ \"EnableBasicAuthentication\": true, \"RestUser\": \" \", \"RestPass\": \"password\" }")]
    [DataRow("{ \"EnableBasicAuthentication\": true, \"RestUser\": \"user\", \"RestPass\": \" \" }")]
    public void Load_RejectsMissingBasicAuthenticationCredentials(string settingsJson)
    {
        var configuration = TestUtility.CreateConfigurationFromJson(settingsJson);

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RestServerSettings.Load(configuration.GetSection("PluginConfiguration")));
    }

    [TestMethod]
    [DataRow("{ \"EnableBasicAuthentication\": false }", false, "", "")]
    [DataRow("{ \"EnableBasicAuthentication\": true, \"RestUser\": \"user\", \"RestPass\": \"password\" }", true, "user", "password")]
    public void Load_AcceptsValidBasicAuthenticationSettings(string settingsJson, bool enabled, string user, string password)
    {
        var configuration = TestUtility.CreateConfigurationFromJson(settingsJson);

        RestServerSettings.Load(configuration.GetSection("PluginConfiguration"));

        Assert.AreEqual(enabled, RestServerSettings.Current.EnableBasicAuthentication);
        Assert.AreEqual(user, RestServerSettings.Current.RestUser);
        Assert.AreEqual(password, RestServerSettings.Current.RestPass);
    }

    [TestMethod]
    public void Load_AcceptsTrustedForwarderSettings()
    {
        var configuration = TestUtility.CreateConfigurationFromJson("""
            {
                "TrustedProxies": ["192.0.2.10"],
                "TrustedNetworks": ["198.51.100.0/24"]
            }
            """);

        RestServerSettings.Load(configuration.GetSection("PluginConfiguration"));

        CollectionAssert.AreEqual(
            new[] { IPAddress.Parse("192.0.2.10") },
            RestServerSettings.Current.TrustedProxies);
        CollectionAssert.AreEqual(
            new[] { IPNetwork.Parse("198.51.100.0/24") },
            RestServerSettings.Current.TrustedNetworks);
    }

    [TestMethod]
    [DataRow("{ \"TrustedProxies\": [\"not-an-address\"] }")]
    [DataRow("{ \"TrustedNetworks\": [\"not-a-network\"] }")]
    public void Load_RejectsInvalidTrustedForwarderSettings(string settingsJson)
    {
        var configuration = TestUtility.CreateConfigurationFromJson(settingsJson);

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RestServerSettings.Load(configuration.GetSection("PluginConfiguration")));
    }
}
