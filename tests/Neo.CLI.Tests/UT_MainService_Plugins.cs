// Copyright (C) 2015-2026 The Neo Project.
//
// UT_MainService_Plugins.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

#nullable enable

using Neo.Plugins;

namespace Neo.CLI.Tests;

[TestClass]
public class UT_MainService_Plugins
{
    // Named after its assembly, so its folder is Plugins/<Name>, as for released plugins.
    public sealed class UninstallTarget : Plugin
    {
        public override string Name => GetType().Assembly.GetName().Name!;
    }

    public sealed class UninstallDependent(string configFile) : Plugin
    {
        public override string ConfigFile => configFile;
    }

    private readonly List<Plugin> _plugins = [];
    private string _dependentConfig = null!;

    [TestInitialize]
    public void TestSetup()
    {
        _dependentConfig = Path.GetTempFileName();
    }

    [TestCleanup]
    public void TestCleanup()
    {
        foreach (var plugin in _plugins)
        {
            Plugin.Plugins.Remove(plugin);
            if (plugin is UninstallTarget && Directory.Exists(plugin.RootPath))
                Directory.Delete(plugin.RootPath, true);
        }
        File.Delete(_dependentConfig);
    }

    private T Track<T>(T plugin) where T : Plugin
    {
        _plugins.Add(plugin);
        return plugin;
    }

    private static UninstallTarget CreateInstalledTarget(UninstallTarget target)
    {
        Directory.CreateDirectory(target.RootPath);
        File.WriteAllText(Path.Combine(target.RootPath, target.Name + ".json"), "{}");
        return target;
    }

    private static string Uninstall(string pluginName)
    {
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        Console.SetError(sw);
        try { TestUtils.InvokeNonPublic(new MainService(), "OnUnInstallCommand", pluginName); }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
        return sw.ToString();
    }

    [TestMethod]
    public void OnUnInstallCommand_NameInOtherCase_DeletesPluginFolder()
    {
        var target = CreateInstalledTarget(Track(new UninstallTarget()));

        var output = Uninstall(target.Name.ToLowerInvariant());

        Assert.IsFalse(Directory.Exists(target.RootPath), output);
        Assert.Contains("Uninstall successful", output);
    }

    [TestMethod]
    public void OnUnInstallCommand_FolderCannotBeDeleted_ReportsFailure()
    {
        var target = Track(new UninstallTarget());
        if (Directory.Exists(target.RootPath)) Directory.Delete(target.RootPath, true);

        var output = Uninstall(target.Name);

        Assert.DoesNotContain("Uninstall successful", output);
        Assert.Contains(target.Name, output);
    }

    [TestMethod]
    public void OnUnInstallCommand_RequiredByAnotherPlugin_KeepsPluginFolder()
    {
        var target = CreateInstalledTarget(Track(new UninstallTarget()));
        File.WriteAllText(_dependentConfig, $$"""{ "Dependency": [ "{{target.Name}}" ] }""");
        Track(new UninstallDependent(_dependentConfig));

        var output = Uninstall(target.Name);

        Assert.IsTrue(Directory.Exists(target.RootPath), output);
        Assert.Contains("is required by other plugins", output);
        Assert.DoesNotContain("Uninstall successful", output);
    }
}
