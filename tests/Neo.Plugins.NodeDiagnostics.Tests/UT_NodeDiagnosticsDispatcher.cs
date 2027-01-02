// Copyright (C) 2015-2026 The Neo Project.
//
// UT_NodeDiagnosticsDispatcher.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using System.Net;
using System.Reflection;
using System.Text.Json;

namespace Neo.Plugins.NodeDiagnostics.Tests;

[TestClass]
public class UT_NodeDiagnosticsDispatcher
{
    [TestMethod]
    public async Task SendEventsAsync_RoutesErrorsToCollectorsAndNotifications()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"),
                    token: "collector-token"),
                new NodeDiagnosticsSinkSettings(
                    "notifications",
                    NodeDiagnosticsSinkKind.Notification,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://notify.example/hooks/node"),
                    token: "notify-token")
            ],
            environment: "unit-test",
            nodeName: "node-1");
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new InvalidOperationException("boom"), true, settings, null);

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsTrue(sent);
        Assert.HasCount(2, handler.Requests);
        var collector = handler.GetCaptured("https://collector.example/v1/events");
        var notify = handler.GetCaptured("https://notify.example/hooks/node");
        Assert.AreEqual("Bearer collector-token", collector.Request.Headers.GetValues("Authorization").Single());
        Assert.IsTrue(collector.Request.Headers.UserAgent.ToString().StartsWith("Neo.NodeDiagnostics/", StringComparison.Ordinal));
        Assert.AreEqual("Bearer notify-token", notify.Request.Headers.GetValues("Authorization").Single());

        using var document = JsonDocument.Parse(collector.Body);
        Assert.AreEqual("neo-node", document.RootElement.GetProperty("serviceName").GetString());
        Assert.AreEqual("unit-test", document.RootElement.GetProperty("environment").GetString());
        Assert.AreEqual("node-1", document.RootElement.GetProperty("nodeName").GetString());
        var item = document.RootElement.GetProperty("events")[0];
        Assert.AreEqual("UnhandledException", item.GetProperty("eventType").GetString());
        Assert.AreEqual("fatal", item.GetProperty("severity").GetString());
        Assert.AreEqual("boom", item.GetProperty("message").GetString());
    }

    [TestMethod]
    public void Dispose_IsIdempotent()
    {
        var settings = NodeDiagnosticsSettings.Create();
        var dispatcher = new NodeDiagnosticsDispatcher(settings, new HttpClient(new TestHttpMessageHandler()), disposeClient: true);
        dispatcher.Dispose();
        dispatcher.Dispose();
    }

    [TestMethod]
    public async Task SendEventsAsync_OverridesDuplicateHeadersAndContentType()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "override-headers",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/override"),
                    token: "new-token",
                    headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["User-Agent"] = "custom-agent/1.0",
                        ["Authorization"] = "Bearer stale-token",
                        ["Content-Type"] = "application/cloudevents+json"
                    })
            ]);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new InvalidOperationException("boom"), false, settings, null);

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsTrue(sent);
        var captured = handler.GetCaptured("https://collector.example/v1/override");
        Assert.AreEqual("custom-agent/1.0", captured.Request.Headers.GetValues("User-Agent").Single());
        Assert.AreEqual("Bearer new-token", captured.Request.Headers.GetValues("Authorization").Single());
        Assert.AreEqual("application/cloudevents+json", captured.Request.Content!.Headers.ContentType!.MediaType);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SendEventsAsync_UsesProviderPayloadForSentry(bool includeStackTrace)
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "sentry",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.Sentry,
                    new Uri("https://sentry.example/api/123/store/"),
                    token: "Sentry sentry_key=public, sentry_version=7",
                    tokenHeader: "X-Sentry-Auth",
                    tokenScheme: "")
            ],
            includeStackTrace: includeStackTrace,
            tags: new Dictionary<string, string>
            {
                ["role"] = "seed"
            });
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new InvalidOperationException("boom"), true, settings, null);

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsTrue(sent);
        Assert.AreEqual("Sentry sentry_key=public, sentry_version=7", handler.Requests[0].Headers.GetValues("X-Sentry-Auth").Single());
        using var document = JsonDocument.Parse(handler.Bodies[0]);
        Assert.AreEqual(nodeEvent.EventId, document.RootElement.GetProperty("event_id").GetString());
        Assert.AreEqual("csharp", document.RootElement.GetProperty("platform").GetString());
        Assert.AreEqual("fatal", document.RootElement.GetProperty("level").GetString());
        Assert.AreEqual("neo-node", document.RootElement.GetProperty("logger").GetString());
        Assert.AreEqual("boom", document.RootElement.GetProperty("message").GetString());
        var exception = document.RootElement.GetProperty("exception").GetProperty("values")[0];
        Assert.AreEqual(typeof(InvalidOperationException).FullName, exception.GetProperty("type").GetString());
        Assert.IsFalse(exception.TryGetProperty("stacktrace", out _));
        var extra = document.RootElement.GetProperty("extra");
        if (includeStackTrace)
            Assert.AreEqual(nodeEvent.StackTrace, extra.GetProperty("exception_text").GetString());
        else
            Assert.AreEqual(JsonValueKind.Null, extra.ValueKind);
        var tags = document.RootElement.GetProperty("tags");
        Assert.AreEqual("UnhandledException", tags.GetProperty("event_type").GetString());
        Assert.AreEqual("seed", tags.GetProperty("role").GetString());
    }

    [TestMethod]
    public async Task SendEventsAsync_UsesProviderPayloadForGoogleCloudErrorReporting()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "google",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.GoogleCloudErrorReporting,
                    new Uri("https://clouderrorreporting.googleapis.com/v1beta1/projects/test/events:report"),
                    token: "gcp-token")
            ]);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new InvalidOperationException("boom"), true, settings, null);

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsTrue(sent);
        Assert.AreEqual("Bearer gcp-token", handler.Requests[0].Headers.GetValues("Authorization").Single());
        using var document = JsonDocument.Parse(handler.Bodies[0]);
        Assert.AreEqual("neo-node", document.RootElement.GetProperty("serviceContext").GetProperty("service").GetString());
        Assert.IsTrue(document.RootElement.TryGetProperty("message", out _));
        Assert.IsTrue(document.RootElement.TryGetProperty("context", out _));
    }

    [TestMethod]
    public async Task Heartbeat_KeepsTickDuringFirstSend()
    {
        var clock = new ManualHeartbeatClock();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncPerEndpointHttpMessageHandler(async (_, token) =>
        {
            if (firstStarted.TrySetResult())
                await finishFirst.Task.WaitAsync(token);
            else
                secondStarted.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(sinks:
        [
            new NodeDiagnosticsSinkSettings("status", NodeDiagnosticsSinkKind.StatusMonitor,
                NodeDiagnosticsProvider.BetterStackHeartbeat, new Uri("https://monitor.example/heartbeat"))
        ], requestTimeoutMilliseconds: 10000);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client) { HeartbeatTimeProvider = clock };

        dispatcher.Start();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(clock.Tick);
        clock.Tick();
        Assert.IsFalse(secondStarted.Task.IsCompleted);

        finishFirst.SetResult();
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task SendHeartbeatAsync_UsesConfiguredHeartbeatSink()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "betterstack",
                    NodeDiagnosticsSinkKind.StatusMonitor,
                    NodeDiagnosticsProvider.BetterStackHeartbeat,
                    new Uri("https://uptime.betterstack.com/api/v1/heartbeat/abcd"))
            ]);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);

        var sent = await dispatcher.SendHeartbeatAsync(CancellationToken.None);

        Assert.IsTrue(sent);
        Assert.HasCount(1, handler.Requests);
        Assert.AreEqual(HttpMethod.Get, handler.Requests[0].Method);
        Assert.AreEqual("https://uptime.betterstack.com/api/v1/heartbeat/abcd", handler.Requests[0].RequestUri!.ToString());
        Assert.AreEqual("", handler.Bodies[0]);
    }

    [TestMethod]
    public async Task SendEventsAsync_IncludesOperatorTags()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"))
            ],
            tags: new Dictionary<string, string>
            {
                ["role"] = "seed",
                ["region"] = "eu"
            });
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.StartupDiagnostic(settings, null);

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsTrue(sent);
        using var document = JsonDocument.Parse(handler.Bodies[0]);
        var tags = document.RootElement.GetProperty("events")[0].GetProperty("tags");
        Assert.AreEqual("seed", tags.GetProperty("role").GetString());
        Assert.AreEqual("eu", tags.GetProperty("region").GetString());
        Assert.AreEqual("StartupDiagnostic", document.RootElement.GetProperty("events")[0].GetProperty("eventType").GetString());
    }

    [TestMethod]
    public async Task SendEventsAsync_IncludesNodeLivenessContext()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "status",
                    NodeDiagnosticsSinkKind.StatusMonitor,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/status"))
            ]);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.Heartbeat(
            settings,
            null,
            new NodeDiagnosticsNodeState(100, 120, 7));

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsTrue(sent);
        using var document = JsonDocument.Parse(handler.Bodies[0]);
        var item = document.RootElement.GetProperty("events")[0];
        Assert.AreEqual("Heartbeat", item.GetProperty("eventType").GetString());
        Assert.IsFalse(item.TryGetProperty("isHeartbeat", out _));
        Assert.AreEqual(100u, item.GetProperty("blockHeight").GetUInt32());
        Assert.AreEqual(120u, item.GetProperty("headerHeight").GetUInt32());
        Assert.AreEqual(7, item.GetProperty("secondsSinceLastBlockAdvance").GetInt32());

        var tags = item.GetProperty("tags");
        Assert.AreEqual("100", tags.GetProperty("block_height").GetString());
        Assert.AreEqual("120", tags.GetProperty("header_height").GetString());
        Assert.AreEqual("7", tags.GetProperty("seconds_since_last_block_advance").GetString());
    }

    [TestMethod]
    public async Task SendConsensusStallIfNeededAsync_SendsOncePerStalledHeight()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"))
            ],
            consensusStallThresholdSeconds: 120);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var now = DateTimeOffset.UtcNow;
        dispatcher.RecordBlockPersisted(100, now - TimeSpan.FromSeconds(121), headerHeight: 110);
        dispatcher.RecordBlockPersisted(100, now.AddSeconds(-2), headerHeight: 120);
        dispatcher.RecordBlockPersisted(100, now.AddSeconds(-1), headerHeight: 110);
        dispatcher.RecordBlockPersisted(99, now.AddSeconds(-1), headerHeight: 119);

        var sent = await dispatcher.SendConsensusStallIfNeededAsync(now, CancellationToken.None);

        // Neither a delayed poll nor the next current poll should rearm the same alert.
        dispatcher.RecordBlockPersisted(99, now, headerHeight: 119);
        dispatcher.RecordBlockPersisted(100, now, headerHeight: 120);
        var duplicate = await dispatcher.SendConsensusStallIfNeededAsync(now.AddSeconds(121), CancellationToken.None);

        Assert.IsTrue(sent);
        Assert.IsFalse(duplicate);
        Assert.HasCount(1, handler.Requests);
        using var document = JsonDocument.Parse(handler.Bodies[0]);
        var item = document.RootElement.GetProperty("events")[0];
        Assert.AreEqual("ConsensusStall", item.GetProperty("eventType").GetString());
        Assert.AreEqual("error", item.GetProperty("severity").GetString());
        Assert.AreEqual(100u, item.GetProperty("blockHeight").GetUInt32());
        Assert.AreEqual(120u, item.GetProperty("headerHeight").GetUInt32());
        Assert.AreEqual(121, item.GetProperty("secondsSinceLastBlockAdvance").GetInt32());
        Assert.AreEqual("consensus", item.GetProperty("source").GetString());
    }

    [TestMethod]
    public async Task SendConsensusStallIfNeededAsync_RetriesSameHeightAfterFailedSend()
    {
        var handler = new TestHttpMessageHandler();
        handler.StatusCodes.Enqueue(HttpStatusCode.InternalServerError);
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"))
            ],
            consensusStallThresholdSeconds: 120,
            maxRetries: 0);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var now = DateTimeOffset.UtcNow;
        dispatcher.RecordBlockPersisted(100, now - TimeSpan.FromSeconds(121));

        var failed = await dispatcher.SendConsensusStallIfNeededAsync(now, CancellationToken.None);
        var retried = await dispatcher.SendConsensusStallIfNeededAsync(now.AddSeconds(1), CancellationToken.None);

        Assert.IsFalse(failed);
        Assert.IsTrue(retried);
        Assert.HasCount(2, handler.Requests);
        using var document = JsonDocument.Parse(handler.Bodies[1]);
        Assert.AreEqual(100u, document.RootElement.GetProperty("events")[0].GetProperty("blockHeight").GetUInt32());
    }

    [TestMethod]
    public async Task SendConsensusStallIfNeededAsync_RetriesOnlyFailedSink()
    {
        var handler = new PerEndpointHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/bad"
                ? HttpStatusCode.Unauthorized
                : HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "notifications",
                    NodeDiagnosticsSinkKind.Notification,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://notify.example/ok")),
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/bad"))
            ],
            consensusStallThresholdSeconds: 60,
            maxRetries: 0);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var now = DateTimeOffset.UtcNow;
        dispatcher.RecordBlockPersisted(100, now - TimeSpan.FromSeconds(121));

        for (var tick = 0; tick < 10; tick++)
        {
            var sent = await dispatcher.SendConsensusStallIfNeededAsync(now.AddSeconds(tick), CancellationToken.None);
            Assert.IsFalse(sent);
        }

        Assert.AreEqual(1, handler.CountFor("/ok"));
        Assert.AreEqual(10, handler.CountFor("/bad"));

        // Once the failing sink recovers, only that sink receives the retry.
        handler.StatusSelector = _ => HttpStatusCode.Accepted;
        Assert.IsTrue(await dispatcher.SendConsensusStallIfNeededAsync(now.AddSeconds(11), CancellationToken.None));
        Assert.IsFalse(await dispatcher.SendConsensusStallIfNeededAsync(now.AddSeconds(12), CancellationToken.None));
        Assert.AreEqual(1, handler.CountFor("/ok"));
        Assert.AreEqual(11, handler.CountFor("/bad"));

        // Advancing to a new block height resets per-sink tracking.
        dispatcher.RecordBlockPersisted(101, now.AddSeconds(13));
        Assert.IsTrue(await dispatcher.SendConsensusStallIfNeededAsync(now.AddSeconds(135), CancellationToken.None));
        Assert.AreEqual(2, handler.CountFor("/ok"));
        Assert.AreEqual(12, handler.CountFor("/bad"));
    }

    [TestMethod]
    public async Task StallAlerts_SendConcurrently()
    {
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncPerEndpointHttpMessageHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/slow")
            {
                await secondSent.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            secondSent.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "slow",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://slow.example/slow")),
                new NodeDiagnosticsSinkSettings(
                    "fast",
                    NodeDiagnosticsSinkKind.Notification,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://fast.example/ok"))
            ],
            consensusStallThresholdSeconds: 60,
            maxRetries: 0);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var now = DateTimeOffset.UtcNow;
        dispatcher.RecordBlockPersisted(100, now - TimeSpan.FromSeconds(121));

        var sent = await dispatcher.SendConsensusStallIfNeededAsync(now, CancellationToken.None);

        Assert.IsFalse(sent);
        Assert.IsTrue(secondSent.Task.IsCompletedSuccessfully);
        Assert.AreEqual(1, handler.CountFor("/ok"));
        Assert.AreEqual(1, handler.CountFor("/slow"));
    }

    [TestMethod]
    public async Task SendEventsAsync_SkipsEventsBelowSinkSeverity()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"),
                    minimumSeverity: NodeDiagnosticsSeverity.Error)
            ]);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.StartupDiagnostic(settings, null) with
        {
            Severity = "warning"
        };

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsFalse(sent);
        Assert.HasCount(0, handler.Requests);
    }

    [TestMethod]
    public void TryEnqueue_ReturnsFalseWhenQueueIsFull()
    {
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"))
            ],
            maxQueueSize: 1,
            batchSize: 1);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, new HttpClient(new TestHttpMessageHandler()));
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new Exception("first"), false, settings, null);

        Assert.IsTrue(dispatcher.TryEnqueue(nodeEvent));
        Assert.IsFalse(dispatcher.TryEnqueue(nodeEvent));
    }

    [TestMethod]
    public void TryEnqueue_ReturnsFalseForFatalOnlyCollectorOnErrorEvent()
    {
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "fatal-only",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"),
                    minimumSeverity: NodeDiagnosticsSeverity.Fatal)
            ]);
        using var client = new HttpClient(new TestHttpMessageHandler());
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var errorEvent = NodeDiagnosticsEvent.FromException("UnobservedTaskException", new InvalidOperationException("non-fatal"), false, settings, null);
        var fatalEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new InvalidOperationException("fatal"), true, settings, null);

        Assert.IsFalse(dispatcher.TryEnqueue(errorEvent));
        Assert.IsTrue(dispatcher.TryEnqueue(fatalEvent));
    }

    [TestMethod]
    public async Task SendEventsAsync_RetriesAndReturnsTrueAfterTransientFailure()
    {
        var handler = new TestHttpMessageHandler();
        handler.StatusCodes.Enqueue(HttpStatusCode.InternalServerError);
        handler.StatusCodes.Enqueue(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"))
            ],
            maxRetries: 1,
            retryDelayMilliseconds: 1);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new Exception("retry"), false, settings, null);

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsTrue(sent);
        Assert.HasCount(2, handler.Requests);
    }

    [TestMethod]
    public async Task SendEventsAsync_ReturnsFalseWhenSinkTimesOut()
    {
        var handler = new TestHttpMessageHandler
        {
            Delay = TimeSpan.FromMilliseconds(200)
        };
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"))
            ],
            requestTimeoutMilliseconds: 50);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new Exception("timeout"), false, settings, null);

        var sent = await dispatcher.SendEventsAsync([nodeEvent], CancellationToken.None);

        Assert.IsFalse(sent);
        Assert.HasCount(1, handler.Requests);
    }

    [TestMethod]
    public void SendNow_UsesFlushTimeout()
    {
        var handler = new TestHttpMessageHandler
        {
            Delay = TimeSpan.FromMilliseconds(200)
        };
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"))
            ],
            requestTimeoutMilliseconds: 1000,
            flushTimeoutMilliseconds: 50);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new Exception("fatal"), true, settings, null);

        Assert.IsFalse(dispatcher.SendNow(nodeEvent));
    }

    [TestMethod]
    public void SendNow_DeliversToHealthySinkWhenFirstSinkTimesOut()
    {
        var handler = new AsyncPerEndpointHttpMessageHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/slow")
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "slow-sink",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://slow.example/slow")),
                new NodeDiagnosticsSinkSettings(
                    "healthy-sink",
                    NodeDiagnosticsSinkKind.Notification,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://healthy.example/ok"))
            ],
            maxRetries: 2,
            retryDelayMilliseconds: 50,
            requestTimeoutMilliseconds: 500,
            flushTimeoutMilliseconds: 150);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        var nodeEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new InvalidOperationException("fatal crash"), true, settings, null);

        var sent = dispatcher.SendNow(nodeEvent);

        Assert.IsFalse(sent);
        Assert.AreEqual(1, handler.CountFor("/ok"));
        using var document = JsonDocument.Parse(handler.BodiesFor("/ok").Single());
        var item = document.RootElement.GetProperty("events")[0];
        Assert.AreEqual("fatal", item.GetProperty("severity").GetString());
        Assert.AreEqual("fatal crash", item.GetProperty("message").GetString());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void ExceptionHandlers_DoNotSubmitToRetiredOrReplacementDispatcher(bool unobserved, bool replace)
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(sinks:
        [
            new NodeDiagnosticsSinkSettings("errors", NodeDiagnosticsSinkKind.ErrorCollector,
                NodeDiagnosticsProvider.CustomWebhook, new Uri("https://collector.example/errors"))
        ]);
        using var dispatcher = new NodeDiagnosticsDispatcher(settings, client);
        using var replacement = new NodeDiagnosticsDispatcher(settings, client);
        using var plugin = new NodeDiagnosticsPlugin();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        try
        {
            var field = typeof(NodeDiagnosticsPlugin).GetField("_dispatcher", flags)!;
            field.SetValue(plugin, dispatcher);
            // Retire the dispatcher after the callback starts but before it can submit the report.
            var retired = false;
            var exception = new CallbackException(() =>
            {
                if (retired) return;
                retired = true;
                if (replace)
                {
                    field.SetValue(plugin, replacement);
                    dispatcher.Dispose();
                }
                else
                {
                    plugin.Dispose();
                }
            });
            if (unobserved)
            {
                var callback = typeof(NodeDiagnosticsPlugin).GetMethod("TaskScheduler_UnobservedTaskException", flags)!;
                var args = new UnobservedTaskExceptionEventArgs(new AggregateException(exception));
                callback.Invoke(plugin, [this, args]);
                Assert.IsFalse(args.Observed);
                var next = new UnobservedTaskExceptionEventArgs(new AggregateException(new Exception("next")));
                callback.Invoke(plugin, [this, next]);
                Assert.AreEqual(replace, next.Observed);
            }
            else
            {
                var callback = typeof(NodeDiagnosticsPlugin).GetMethod("CurrentDomain_UnhandledException", flags)!;
                var args = new UnhandledExceptionEventArgs(exception, isTerminating: true);
                callback.Invoke(plugin, [this, args]);
                Assert.IsEmpty(handler.Requests);
                callback.Invoke(plugin, [this, new UnhandledExceptionEventArgs(new Exception("next"), isTerminating: true)]);
                Assert.HasCount(replace ? 1 : 0, handler.Requests);
            }
            Assert.IsTrue(retired);
        }
        finally
        {
            Plugin.Plugins.Remove(plugin);
        }
    }

    private sealed class CallbackException(Action onMessage) : Exception
    {
        public override string Message
        {
            get
            {
                onMessage();
                return "test error";
            }
        }
    }

    [TestMethod]
    public void ExceptionHandlers_UseCachedNodeStateWithoutQueryingSystem()
    {
        var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        var settings = NodeDiagnosticsSettings.Create(
            sinks:
            [
                new NodeDiagnosticsSinkSettings(
                    "custom-errors",
                    NodeDiagnosticsSinkKind.ErrorCollector,
                    NodeDiagnosticsProvider.CustomWebhook,
                    new Uri("https://collector.example/v1/events"))
            ]);
        var providerCalls = 0;
        using var dispatcher = new NodeDiagnosticsDispatcher(
            settings,
            () =>
            {
                Interlocked.Increment(ref providerCalls);
                throw new InvalidOperationException("System provider should not be called synchronously in exception handlers.");
            },
            client);
        dispatcher.RecordBlockPersisted(100, DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5), headerHeight: 120);

        var errorEvent = NodeDiagnosticsEvent.FromException("UnobservedTaskException", new InvalidOperationException("queued"), false, settings, null);
        var fatalEvent = NodeDiagnosticsEvent.FromException("UnhandledException", new InvalidOperationException("fatal"), true, settings, null);

        Assert.IsTrue(dispatcher.TryEnqueue(errorEvent));
        Assert.IsTrue(dispatcher.SendNow(fatalEvent));
        Assert.AreEqual(0, providerCalls);

        using var document = JsonDocument.Parse(handler.Bodies.Single());
        var item = document.RootElement.GetProperty("events")[0];
        Assert.AreEqual(100u, item.GetProperty("blockHeight").GetUInt32());
        Assert.AreEqual(120u, item.GetProperty("headerHeight").GetUInt32());
        Assert.IsGreaterThanOrEqualTo(5, item.GetProperty("secondsSinceLastBlockAdvance").GetInt32());
    }

    private sealed class ManualHeartbeatClock : System.TimeProvider
    {
        public Action Tick { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            Tick = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class TestHttpMessageHandler : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        private readonly List<(HttpRequestMessage Request, string Body)> _captured = new();

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> Bodies { get; } = new();
        public Queue<HttpStatusCode> StatusCodes { get; } = new();
        public TimeSpan Delay { get; init; }

        public (HttpRequestMessage Request, string Body) GetCaptured(string uri)
        {
            lock (_lock)
                return _captured.Single(p => p.Request.RequestUri!.ToString() == uri);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_lock)
                Requests.Add(request);

            if (Delay > TimeSpan.Zero)
                await Task.Delay(Delay, cancellationToken);

            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);

            HttpStatusCode statusCode;
            lock (_lock)
            {
                Bodies.Add(body);
                _captured.Add((request, body));
                statusCode = StatusCodes.Count == 0
                    ? HttpStatusCode.Accepted
                    : StatusCodes.Dequeue();
            }

            return new HttpResponseMessage(statusCode);
        }
    }

    private sealed class PerEndpointHttpMessageHandler(Func<HttpRequestMessage, HttpStatusCode> statusSelector) : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        private readonly List<string> _paths = [];

        public Func<HttpRequestMessage, HttpStatusCode> StatusSelector { get; set; } = statusSelector;

        public int CountFor(string path)
        {
            lock (_lock)
                return _paths.Count(p => p == path);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_lock)
                _paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(StatusSelector(request)));
        }
    }

    private sealed class AsyncPerEndpointHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        private readonly List<(string Path, string Body)> _requests = [];

        public int CountFor(string path)
        {
            lock (_lock)
                return _requests.Count(p => p.Path == path);
        }

        public string[] BodiesFor(string path)
        {
            lock (_lock)
                return _requests.Where(p => p.Path == path).Select(p => p.Body).ToArray();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = await responder(request, cancellationToken);
            lock (_lock)
                _requests.Add((request.RequestUri!.AbsolutePath, body));
            return response;
        }
    }
}
