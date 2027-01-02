// Copyright (C) 2015-2026 The Neo Project.
//
// NodeDiagnosticsDispatcher.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.SmartContract.Native;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;

namespace Neo.Plugins.NodeDiagnostics;

internal sealed class NodeDiagnosticsDispatcher : IDisposable
{
    private readonly NodeDiagnosticsSettings _settings;
    private readonly Func<NeoSystem?> _systemProvider;
    private readonly HttpClient _httpClient;
    private readonly bool _disposeClient;
    private readonly Channel<NodeDiagnosticsEvent> _channel;
    private readonly CancellationTokenSource _shutdown = new();
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ConsensusStallCheckInterval = TimeSpan.FromSeconds(1);
    private static readonly string UserAgent = $"Neo.NodeDiagnostics/{typeof(NodeDiagnosticsPlugin).Assembly.GetName().Version?.ToString() ?? "unknown"}";
    private Task? _eventWorker;
    private Task? _heartbeatWorker;
    private Task? _consensusStallWorker;
    private int _disposed;
    private long _droppedEvents;
    private readonly Lock _dropWarningLock = new();
    private DateTimeOffset _lastDropWarning = DateTimeOffset.MinValue;
    private readonly Lock _livenessLock = new();
    private uint? _lastObservedBlockHeight;
    private uint? _lastObservedHeaderHeight;
    private DateTimeOffset? _lastBlockAdvanceAt;
    private uint? _lastReportedConsensusStallHeight;
    private readonly HashSet<int> _reportedConsensusStallSinkIndices = [];

    internal System.TimeProvider HeartbeatTimeProvider { get; init; } = System.TimeProvider.System;

    public NodeDiagnosticsDispatcher(NodeDiagnosticsSettings settings, Func<NeoSystem?> systemProvider)
        : this(settings, systemProvider, new HttpClient(), disposeClient: true) { }

    internal NodeDiagnosticsDispatcher(NodeDiagnosticsSettings settings, HttpClient httpClient, bool disposeClient = false)
        : this(settings, () => null, httpClient, disposeClient) { }

    internal NodeDiagnosticsDispatcher(NodeDiagnosticsSettings settings, Func<NeoSystem?> systemProvider, HttpClient httpClient, bool disposeClient = false)
    {
        _settings = settings;
        _systemProvider = systemProvider;
        _httpClient = httpClient;
        _disposeClient = disposeClient;
        _channel = Channel.CreateBounded<NodeDiagnosticsEvent>(new BoundedChannelOptions(settings.MaxQueueSize)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    public void Start()
    {
        if (!_settings.Enabled) return;
        if (_settings.HasEventSinks && _eventWorker is null)
            _eventWorker = Task.Run(ProcessQueueAsync);
        if (_settings.HasHeartbeatSinks && _heartbeatWorker is null)
            _heartbeatWorker = Task.Run(ProcessHeartbeatAsync);
        if (_settings.HasEventSinks && _consensusStallWorker is null)
            _consensusStallWorker = Task.Run(ProcessConsensusStallAsync);
    }

    public bool TryEnqueue(NodeDiagnosticsEvent nodeEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_settings.Enabled || !_settings.HasEventSinks) return false;
        if (!_settings.Sinks.Any(sink => sink.Accepts(nodeEvent))) return false;
        nodeEvent = EnrichWithNodeState(nodeEvent);

        // FullMode.Wait makes TryWrite return false immediately when full without blocking.
        if (_channel.Writer.TryWrite(nodeEvent)) return true;

        WarnOnDrop();
        return false;
    }

    private void WarnOnDrop()
    {
        var dropped = Interlocked.Increment(ref _droppedEvents);
        lock (_dropWarningLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _lastDropWarning > TimeSpan.FromMinutes(1))
            {
                _lastDropWarning = now;
                Logs.RuntimeLogger.Warning(
                    "NodeDiagnostics event queue is full. Dropped {DroppedEvents} events. Increase MaxQueueSize or reduce sink latency.",
                    dropped);
            }
        }
    }

    public bool SendNow(NodeDiagnosticsEvent nodeEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_settings.Enabled || !_settings.Sinks.Any(sink => sink.Accepts(nodeEvent))) return false;
        nodeEvent = EnrichWithNodeState(nodeEvent);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(_settings.FlushTimeoutMilliseconds));
        try
        {
            // Fatal exception handling needs a bounded synchronous flush before the process exits.
            return SendEventsAsync([nodeEvent], timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Logs.RuntimeLogger.Warning(ex, "NodeDiagnostics failed to flush event");
            return false;
        }
    }

    internal Task<bool> SendHeartbeatAsync(CancellationToken cancellationToken)
    {
        var system = _systemProvider();
        return SendEventsAsync([NodeDiagnosticsEvent.Heartbeat(_settings, system, RefreshNodeState(system, DateTimeOffset.UtcNow))], cancellationToken);
    }

    internal void RecordBlockPersisted(uint blockIndex, uint? headerHeight = null) =>
        RecordBlockPersisted(blockIndex, DateTimeOffset.UtcNow, headerHeight);

    internal void RecordBlockPersisted(uint blockIndex, DateTimeOffset timestamp, uint? headerHeight = null) =>
        ObserveBlockHeight(blockIndex, timestamp, headerHeight);

    internal async Task<bool> SendConsensusStallIfNeededAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var system = _systemProvider();
        var nodeState = RefreshNodeState(system, now);
        if (nodeState.BlockHeight is not { } blockHeight || nodeState.SecondsSinceLastBlockAdvance is null)
            return false;
        if (nodeState.SecondsSinceLastBlockAdvance.Value < _settings.ConsensusStallThresholdSeconds)
            return false;

        var events = new[] { NodeDiagnosticsEvent.ConsensusStall(_settings, system, nodeState) };
        var pendingSinks = GetPendingConsensusStallSinks(blockHeight, events[0]);
        if (pendingSinks.Length == 0) return false;

        // Track delivery per sink so retrying a failing sink does not re-alert healthy sinks for the same height.
        var results = await Task.WhenAll(pendingSinks.Select(async entry =>
        {
            var sent = await SendToSinkAsync(entry.Sink, events, cancellationToken).ConfigureAwait(false);
            if (sent)
                MarkConsensusStallReported(blockHeight, entry.Index);
            return sent;
        })).ConfigureAwait(false);

        return results.All(static sent => sent);
    }

    internal async Task<bool> SendEventsAsync(IReadOnlyList<NodeDiagnosticsEvent> events, CancellationToken cancellationToken)
    {
        if (events.Count == 0 || !_settings.Enabled) return false;

        var sinks = _settings.Sinks
            .Where(sink => sink.Enabled && events.Any(sink.Accepts))
            .ToArray();
        if (sinks.Length == 0) return false;

        var results = await Task.WhenAll(
            sinks.Select(sink => SendToSinkAsync(sink, events.Where(sink.Accepts).ToArray(), cancellationToken)))
            .ConfigureAwait(false);

        return results.All(static sent => sent);
    }

    private async Task<bool> SendToSinkAsync(NodeDiagnosticsSinkSettings sink, IReadOnlyList<NodeDiagnosticsEvent> events, CancellationToken cancellationToken)
    {
        if (events.Count == 0) return false;

        if (sink.Provider is NodeDiagnosticsProvider.Sentry or NodeDiagnosticsProvider.GoogleCloudErrorReporting)
        {
            var allSucceeded = true;
            foreach (var nodeEvent in events)
                allSucceeded &= await SendPayloadWithRetryAsync(sink, CreateProviderPayload(sink.Provider, nodeEvent), cancellationToken).ConfigureAwait(false);
            return allSucceeded;
        }

        if (sink.Provider is NodeDiagnosticsProvider.BetterStackHeartbeat or NodeDiagnosticsProvider.HealthchecksHeartbeat)
            return await SendPayloadWithRetryAsync(sink, null, cancellationToken).ConfigureAwait(false);

        return await SendPayloadWithRetryAsync(
            sink,
            new NodeDiagnosticsBatchPayload(
                ServiceName: _settings.ServiceName,
                Environment: _settings.Environment,
                NodeName: string.IsNullOrWhiteSpace(_settings.NodeName) ? null : _settings.NodeName,
                SentAt: DateTimeOffset.UtcNow,
                Events: events),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> SendPayloadWithRetryAsync(NodeDiagnosticsSinkSettings sink, object? payload, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt <= _settings.MaxRetries; attempt++)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(_settings.RequestTimeoutMilliseconds));
                using var request = new HttpRequestMessage(new HttpMethod(sink.Method), sink.Endpoint);
                request.Headers.Remove("User-Agent");
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                if (payload is not null && sink.Method != "GET")
                    request.Content = JsonContent.Create(payload, options: SerializerOptions);

                foreach (var header in sink.Headers)
                    SetHeader(request, header.Key, header.Value);
                AddToken(request, sink);

                using var response = await _httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return true;

                Logs.RuntimeLogger.Warning(
                    "NodeDiagnostics sink {SinkName} failed with status {StatusCode}",
                    sink.Name,
                    (int)response.StatusCode);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                Logs.RuntimeLogger.Warning(
                    "NodeDiagnostics sink {SinkName} timed out after {TimeoutMilliseconds} ms",
                    sink.Name,
                    _settings.RequestTimeoutMilliseconds);
            }
            catch (Exception ex)
            {
                Logs.RuntimeLogger.Warning(ex, "NodeDiagnostics sink {SinkName} upload attempt failed", sink.Name);
            }

            if (attempt < _settings.MaxRetries)
            {
                try
                {
                    await Task.Delay(_settings.RetryDelay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static void SetHeader(HttpRequestMessage request, string name, string value)
    {
        if (request.Headers.TryGetValues(name, out _))
            request.Headers.Remove(name);
        if (!request.Headers.TryAddWithoutValidation(name, value) && request.Content is not null)
        {
            if (request.Content.Headers.TryGetValues(name, out _))
                request.Content.Headers.Remove(name);
            request.Content.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private static void AddToken(HttpRequestMessage request, NodeDiagnosticsSinkSettings sink)
    {
        if (string.IsNullOrEmpty(sink.Token)) return;
        var value = string.IsNullOrWhiteSpace(sink.TokenScheme)
            ? sink.Token
            : $"{sink.TokenScheme} {sink.Token}";
        SetHeader(request, sink.TokenHeader, value);
    }

    private static object CreateProviderPayload(NodeDiagnosticsProvider provider, NodeDiagnosticsEvent nodeEvent) =>
        provider switch
        {
            NodeDiagnosticsProvider.Sentry => new
            {
                event_id = nodeEvent.EventId,
                timestamp = nodeEvent.Timestamp,
                platform = "csharp",
                level = nodeEvent.Severity,
                logger = "neo-node",
                server_name = nodeEvent.NodeName,
                release = nodeEvent.NodeVersion,
                environment = nodeEvent.Environment,
                message = nodeEvent.Message,
                exception = nodeEvent.ExceptionType is null
                    ? null
                    : new
                    {
                        values = new[]
                        {
                            new
                            {
                                type = nodeEvent.ExceptionType,
                                value = nodeEvent.Message
                            }
                        }
                    },
                // Sentry's stacktrace field requires structured frames. We only retain the exception text.
                extra = nodeEvent.StackTrace is null ? null : new { exception_text = nodeEvent.StackTrace },
                tags = CreateTags(nodeEvent)
            },
            NodeDiagnosticsProvider.GoogleCloudErrorReporting => new
            {
                serviceContext = new
                {
                    service = nodeEvent.ServiceName,
                    version = nodeEvent.NodeVersion ?? nodeEvent.PluginVersion
                },
                message = nodeEvent.StackTrace ?? nodeEvent.Message,
                context = new
                {
                    reportLocation = new
                    {
                        filePath = nodeEvent.Source ?? "neo-node",
                        functionName = nodeEvent.EventType,
                        lineNumber = 0
                    }
                }
            },
            _ => nodeEvent
        };

    private static Dictionary<string, string> CreateTags(NodeDiagnosticsEvent nodeEvent)
    {
        var tags = new Dictionary<string, string>();
        foreach (var tag in nodeEvent.Tags)
            if (!string.IsNullOrWhiteSpace(tag.Key) && !string.IsNullOrWhiteSpace(tag.Value))
                tags[tag.Key] = tag.Value;
        tags["event_type"] = nodeEvent.EventType;
        tags["fingerprint"] = nodeEvent.Fingerprint;
        if (nodeEvent.Network is not null)
            tags["network"] = nodeEvent.Network.Value.ToString("X8");
        if (nodeEvent.BlockHeight is not null)
            tags["block_height"] = nodeEvent.BlockHeight.Value.ToString();
        if (nodeEvent.HeaderHeight is not null)
            tags["header_height"] = nodeEvent.HeaderHeight.Value.ToString();
        if (nodeEvent.SecondsSinceLastBlockAdvance is not null)
            tags["seconds_since_last_block_advance"] = nodeEvent.SecondsSinceLastBlockAdvance.Value.ToString();
        return tags;
    }

    private NodeDiagnosticsEvent EnrichWithNodeState(NodeDiagnosticsEvent nodeEvent)
    {
        if (nodeEvent.BlockHeight is not null) return nodeEvent;
        var state = GetCachedNodeState(DateTimeOffset.UtcNow);
        return nodeEvent with
        {
            BlockHeight = state.BlockHeight,
            HeaderHeight = state.HeaderHeight,
            SecondsSinceLastBlockAdvance = state.SecondsSinceLastBlockAdvance
        };
    }

    private NodeDiagnosticsNodeState RefreshNodeState(NeoSystem? system, DateTimeOffset now)
    {
        if (system is not null)
        {
            try
            {
                var blockHeight = NativeContract.Ledger.CurrentIndex(system.StoreView);
                var headerHeight = system.HeaderCache.Last?.Index ?? blockHeight;
                ObserveBlockHeight(blockHeight, now, headerHeight);
            }
            catch (Exception ex)
            {
                Logs.RuntimeLogger.Debug(ex, "NodeDiagnostics failed to read node liveness state");
            }
        }

        return GetCachedNodeState(now);
    }

    private NodeDiagnosticsNodeState GetCachedNodeState(DateTimeOffset now)
    {
        uint? lastObservedBlockHeight;
        uint? lastObservedHeaderHeight;
        DateTimeOffset? lastBlockAdvanceAt;
        lock (_livenessLock)
        {
            lastObservedBlockHeight = _lastObservedBlockHeight;
            lastObservedHeaderHeight = _lastObservedHeaderHeight;
            lastBlockAdvanceAt = _lastBlockAdvanceAt;
        }

        int? secondsSinceLastBlockAdvance = lastBlockAdvanceAt is null
            ? null
            : Math.Max(0, (int)(now - lastBlockAdvanceAt.Value).TotalSeconds);

        return new NodeDiagnosticsNodeState(
            lastObservedBlockHeight,
            lastObservedHeaderHeight,
            secondsSinceLastBlockAdvance);
    }

    private void ObserveBlockHeight(uint blockHeight, DateTimeOffset timestamp, uint? headerHeight = null)
    {
        lock (_livenessLock)
        {
            // A ledger read may finish after a newer block has already been committed.
            if (_lastObservedBlockHeight is uint previous && blockHeight < previous) return;

            if (headerHeight is not null)
            {
                var effectiveHeaderHeight = Math.Max(headerHeight.Value, blockHeight);
                if (_lastObservedHeaderHeight is null || effectiveHeaderHeight > _lastObservedHeaderHeight.Value)
                    _lastObservedHeaderHeight = effectiveHeaderHeight;
            }
            else if (_lastObservedHeaderHeight is not null && _lastObservedHeaderHeight.Value < blockHeight)
            {
                _lastObservedHeaderHeight = blockHeight;
            }

            if (_lastObservedBlockHeight == blockHeight) return;
            _lastObservedBlockHeight = blockHeight;
            _lastBlockAdvanceAt = timestamp;
            _lastReportedConsensusStallHeight = null;
            _reportedConsensusStallSinkIndices.Clear();
        }
    }

    private (int Index, NodeDiagnosticsSinkSettings Sink)[] GetPendingConsensusStallSinks(uint blockHeight, NodeDiagnosticsEvent consensusEvent)
    {
        if (!_settings.Enabled) return [];

        lock (_livenessLock)
        {
            if (_lastObservedBlockHeight != blockHeight) return [];

            if (_lastReportedConsensusStallHeight != blockHeight)
            {
                _lastReportedConsensusStallHeight = blockHeight;
                _reportedConsensusStallSinkIndices.Clear();
            }

            var pending = new List<(int Index, NodeDiagnosticsSinkSettings Sink)>();
            for (var i = 0; i < _settings.Sinks.Count; i++)
            {
                var sink = _settings.Sinks[i];
                if (sink.Enabled && sink.Accepts(consensusEvent) && !_reportedConsensusStallSinkIndices.Contains(i))
                    pending.Add((i, sink));
            }

            return pending.ToArray();
        }
    }

    private void MarkConsensusStallReported(uint blockHeight, int sinkIndex)
    {
        lock (_livenessLock)
        {
            // A block persisted while the report was in flight resets the tracking.
            if (_lastObservedBlockHeight == blockHeight && _lastReportedConsensusStallHeight == blockHeight)
                _reportedConsensusStallSinkIndices.Add(sinkIndex);
        }
    }

    private async Task ProcessQueueAsync()
    {
        var batch = new List<NodeDiagnosticsEvent>(_settings.BatchSize);

        try
        {
            while (await _channel.Reader.WaitToReadAsync(_shutdown.Token).ConfigureAwait(false))
            {
                while (batch.Count < _settings.BatchSize && _channel.Reader.TryRead(out var nodeEvent))
                    batch.Add(nodeEvent);

                if (batch.Count == 0) continue;

                await SendEventsAsync(batch, _shutdown.Token).ConfigureAwait(false);
                batch.Clear();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Expected during plugin shutdown.
        }
        catch (Exception ex)
        {
            Logs.RuntimeLogger.Warning(ex, "NodeDiagnostics queue processing stopped");
        }
    }

    private async Task ProcessHeartbeatAsync()
    {
        try
        {
            // Start the interval before the first send so a slow response does not delay the next tick.
            using var timer = new PeriodicTimer(_settings.HeartbeatInterval, HeartbeatTimeProvider);
            do
            {
                await SendHeartbeatAsync(_shutdown.Token).ConfigureAwait(false);
            } while (await timer.WaitForNextTickAsync(_shutdown.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Expected during plugin shutdown.
        }
        catch (Exception ex)
        {
            Logs.RuntimeLogger.Warning(ex, "NodeDiagnostics heartbeat processing stopped");
        }
    }

    private async Task ProcessConsensusStallAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                await SendConsensusStallIfNeededAsync(DateTimeOffset.UtcNow, _shutdown.Token).ConfigureAwait(false);
                await Task.Delay(ConsensusStallCheckInterval, _shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Expected during plugin shutdown.
        }
        catch (Exception ex)
        {
            Logs.RuntimeLogger.Warning(ex, "NodeDiagnostics consensus stall processing stopped");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _channel.Writer.TryComplete();
        _shutdown.Cancel();
        WaitForWorkers();
        _shutdown.Dispose();
        if (_disposeClient)
            _httpClient.Dispose();
    }

    private void WaitForWorkers()
    {
        var workers = new[] { _eventWorker, _heartbeatWorker, _consensusStallWorker }
            .Where(static worker => worker is not null)
            .Cast<Task>()
            .ToArray();
        if (workers.Length == 0) return;

        var timeout = TimeSpan.FromMilliseconds(Math.Max(2000, _settings.RequestTimeoutMilliseconds + 500));
        try
        {
            if (!Task.WaitAll(workers, timeout))
                Logs.RuntimeLogger.Warning(
                    "NodeDiagnostics worker shutdown timed out after {TimeoutMilliseconds} ms",
                    (int)timeout.TotalMilliseconds);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(static p => p is OperationCanceledException))
        {
        }
        catch (Exception ex)
        {
            Logs.RuntimeLogger.Warning(ex, "NodeDiagnostics worker shutdown failed");
        }
    }

    private sealed record NodeDiagnosticsBatchPayload(
        string ServiceName,
        string Environment,
        string? NodeName,
        DateTimeOffset SentAt,
        IReadOnlyList<NodeDiagnosticsEvent> Events);
}
