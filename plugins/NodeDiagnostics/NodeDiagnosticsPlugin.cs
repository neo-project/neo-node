// Copyright (C) 2015-2026 The Neo Project.
//
// NodeDiagnosticsPlugin.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using static System.IO.Path;

namespace Neo.Plugins.NodeDiagnostics;

/// <summary>
/// Captures node process failures and liveness diagnostics and forwards them to configured monitoring sinks.
/// </summary>
public sealed class NodeDiagnosticsPlugin : Plugin
{
    private readonly Lock _lifecycleLock = new();
    private NodeDiagnosticsSettings _settings = NodeDiagnosticsSettings.Default;
    private NodeDiagnosticsDispatcher? _dispatcher;
    private NeoSystem? _system;
    private bool _subscribedUnhandledExceptions;
    private bool _subscribedUnobservedTaskExceptions;
    private bool _subscribedBlockLiveness;

    public override string Name => "NodeDiagnostics";
    public override string Description => "Collects node diagnostics events, reports failures, and publishes status heartbeats to configured monitoring services.";
    public override string ConfigFile => Combine(RootPath, "NodeDiagnostics.json");
    protected override UnhandledExceptionPolicy ExceptionPolicy => _settings.ExceptionPolicy;

    protected override void Configure()
    {
        NodeDiagnosticsDispatcher? oldDispatcher = null;
        lock (_lifecycleLock)
        {
            NodeDiagnosticsSettings.Load(GetConfiguration());
            _settings = NodeDiagnosticsSettings.Default;
            if (_system is not { } system) return;

            Unsubscribe();
            oldDispatcher = _dispatcher;
            _dispatcher = null;
            if (_settings.Enabled)
            {
                _dispatcher = new NodeDiagnosticsDispatcher(_settings, () => system);
                _dispatcher.Start();
                Subscribe();
            }
        }
        oldDispatcher?.Dispose();
    }

    protected override void OnSystemLoaded(NeoSystem system)
    {
        NodeDiagnosticsDispatcher? oldDispatcher = null;
        lock (_lifecycleLock)
        {
            _system = system;
            Unsubscribe();
            oldDispatcher = _dispatcher;
            _dispatcher = null;

            if (!_settings.Enabled)
            {
                Logs.RuntimeLogger.Information("NodeDiagnostics plugin is disabled");
            }
            else
            {
                _dispatcher = new NodeDiagnosticsDispatcher(_settings, () => system);
                _dispatcher.Start();
                Subscribe();
                if (_settings.HasEventSinks && _settings.SendStartupDiagnosticEvent)
                    _dispatcher.TryEnqueue(NodeDiagnosticsEvent.StartupDiagnostic(_settings, _system));
                Logs.RuntimeLogger.Information("NodeDiagnostics plugin started");
            }
        }
        oldDispatcher?.Dispose();
    }

    public override void Dispose()
    {
        NodeDiagnosticsDispatcher? oldDispatcher;
        lock (_lifecycleLock)
        {
            Unsubscribe();
            oldDispatcher = _dispatcher;
            _dispatcher = null;
            _system = null;
        }
        oldDispatcher?.Dispose();
        base.Dispose();
    }

    private void Subscribe()
    {
        if (_settings.HasEventSinks && _settings.CaptureUnhandledExceptions)
        {
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            _subscribedUnhandledExceptions = true;
        }
        if (_settings.HasEventSinks && _settings.CaptureUnobservedTaskExceptions)
        {
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
            _subscribedUnobservedTaskExceptions = true;
        }
        if (_settings.HasHeartbeatSinks || _settings.HasEventSinks)
        {
            Blockchain.Committed += Blockchain_Committed_Handler;
            _subscribedBlockLiveness = true;
        }
    }

    private void Unsubscribe()
    {
        if (_subscribedUnhandledExceptions)
        {
            AppDomain.CurrentDomain.UnhandledException -= CurrentDomain_UnhandledException;
            _subscribedUnhandledExceptions = false;
        }
        if (_subscribedUnobservedTaskExceptions)
        {
            TaskScheduler.UnobservedTaskException -= TaskScheduler_UnobservedTaskException;
            _subscribedUnobservedTaskExceptions = false;
        }
        if (_subscribedBlockLiveness)
        {
            Blockchain.Committed -= Blockchain_Committed_Handler;
            _subscribedBlockLiveness = false;
        }
    }

    private (NodeDiagnosticsDispatcher? Dispatcher, NodeDiagnosticsSettings Settings, NeoSystem? System) GetEventContext()
    {
        // Keep each callback on one configuration without holding the lock during formatting or I/O.
        lock (_lifecycleLock) return (_dispatcher, _settings, _system);
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var (dispatcher, settings, system) = GetEventContext();
        if (dispatcher is null) return;

        var report = e.ExceptionObject is Exception exception
            ? NodeDiagnosticsEvent.FromException("UnhandledException", exception, e.IsTerminating, settings, system)
            : NodeDiagnosticsEvent.FromObject("UnhandledException", e.ExceptionObject, e.IsTerminating, settings, system);

        if (e.IsTerminating)
            dispatcher.SendNow(report);
        else
            dispatcher.TryEnqueue(report);
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        var (dispatcher, settings, system) = GetEventContext();
        if (dispatcher is null) return;

        var report = NodeDiagnosticsEvent.FromException("UnobservedTaskException", e.Exception, false, settings, system);
        // Observe only after the report is queued, so a dropped event keeps its normal process-wide path.
        if (dispatcher.TryEnqueue(report))
            e.SetObserved();
    }

    internal void OnBlockCommitted(NeoSystem system, Block block)
    {
        var (dispatcher, _, currentSystem) = GetEventContext();
        if (!ReferenceEquals(system, currentSystem)) return;
        dispatcher?.RecordBlockPersisted(block.Index, system.HeaderCache.Last?.Index ?? block.Index);
    }

    private void Blockchain_Committed_Handler(NeoSystem system, Block block) =>
        OnBlockCommitted(system, block);
}
