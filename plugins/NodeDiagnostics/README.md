# NodeDiagnostics

NodeDiagnostics provides lightweight diagnostics telemetry for Neo nodes. It can send crash and runtime exception events to error analysis services, publish node liveness heartbeats to uptime monitors, and notify operator-owned webhooks when the node reports an exception.

The plugin is disabled until at least one sink has a non-empty `Endpoint`.

## Supported sinks

Each item in `Sinks` has a `Kind` and a `Provider`.

- `ErrorCollector`: receives exception and crash events.
- `StatusMonitor`: receives periodic heartbeats while the node process is running, including node height liveness fields when sent to a webhook-compatible sink.
- `Notification`: receives exception events intended for alerting workflows.

Available providers:

- `CustomWebhook`: generic JSON webhook for internal gateways, alert routers, or vendor-specific wrappers.
- `Sentry`: experimental provider-specific payload for a configured Sentry ingestion URL.
- `GoogleCloudErrorReporting`: experimental provider-specific payload for the Google Cloud Error Reporting `events.report` API.
- `BetterStackHeartbeat`: sends periodic requests to a Better Stack heartbeat URL.
- `HealthchecksHeartbeat`: sends periodic requests to a Healthchecks-compatible ping URL.

## Configuration

Configure the plugin in `NodeDiagnostics.json`.

```json
{
  "PluginConfiguration": {
    "Environment": "production",
    "ServiceName": "neo-node",
    "NodeName": "seed-1",
    "Tags": {
      "role": "seed",
      "region": "eu"
    },
    "SendStartupDiagnosticEvent": false,
    "HeartbeatIntervalSeconds": 60,
    "ConsensusStallThresholdSeconds": 120,
    "RequestTimeoutMilliseconds": 5000,
    "MaxRetries": 3,
    "Sinks": [
      {
        "Name": "internal-errors",
        "Kind": "ErrorCollector",
        "Provider": "CustomWebhook",
        "Endpoint": "https://ops.example.com/neo/errors",
        "Token": "replace-with-secret",
        "TokenHeader": "Authorization",
        "TokenScheme": "Bearer",
        "MinimumSeverity": "Error"
      },
      {
        "Name": "betterstack",
        "Kind": "StatusMonitor",
        "Provider": "BetterStackHeartbeat",
        "Endpoint": "https://uptime.betterstack.com/api/v1/heartbeat/replace-with-id"
      }
    ]
  }
}
```

Do not commit production tokens to source control. Prefer injecting the final plugin configuration from deployment tooling or a secret manager.

All sink endpoints must use HTTPS. Heartbeat providers and Google Cloud Error Reporting can carry secrets in the endpoint path or query (for example `http://hc-ping.com/<uuid>`), so plain HTTP is rejected for every enabled sink.

Set `SendStartupDiagnosticEvent` to `true` during rollout if you want the plugin to send a single error-level diagnostic event on startup. This is useful for confirming that endpoint, token, header, and payload settings are accepted by the target platform. Turn it off after validation if the target platform should only receive real failures.

For process-level uptime, configure a Better Stack or Healthchecks heartbeat URL. For node-level liveness, configure a `CustomWebhook` sink with `Kind` set to `StatusMonitor`; heartbeat payloads include block height, header height, and the number of seconds since the local block height last advanced.

If the local block height does not advance for `ConsensusStallThresholdSeconds` seconds, the plugin sends a `ConsensusStall` error event to error collector and notification sinks. The default threshold is 120 seconds, which covers at least one DBFT view-change window at default settings. The same stalled height is reported once; a failed upload is retried on the next check and reporting resets after the next persisted block.

## Reliability behavior

- Exception events are queued in memory and sent in batches where the provider supports batching.
- Heartbeats can include block height, header height, and block-advance age so external monitors can detect stalled synchronization or consensus progress.
- Consensus stalls are reported as error events when no local block is persisted within `ConsensusStallThresholdSeconds`.
- Fatal unhandled exceptions are flushed immediately with `FlushTimeoutMilliseconds`.
- Each HTTP request is bounded by `RequestTimeoutMilliseconds`.
- Failed requests are retried up to `MaxRetries` with `RetryDelayMilliseconds` between attempts.
- If the queue fills, new events are dropped and the runtime logger emits a throttled warning.

## Provider notes

- Better Stack and Healthchecks heartbeats usually provide a dedicated URL. Put that URL in `Endpoint`.
- `CustomWebhook` is the most stable production integration point when routing through an operator-owned gateway or when a vendor contract differs from the built-in payloads.
- Google Cloud Error Reporting support is experimental. Verify the project endpoint, API enablement, authentication mode, and payload acceptance with `SendStartupDiagnosticEvent` before relying on it in production. It can use an API key in the endpoint URL or an authorization header configured with `Token`, `TokenHeader`, and `TokenScheme`.
- Sentry support is experimental. Deployments differ between DSN store endpoints and envelope endpoints, so configure `Endpoint` and token headers to match the ingestion endpoint used by the target deployment and validate delivery during rollout.
