# Running Hookline

## Configuration

All settings can be set as environment variables. Put `__` between the section and the name.

| Setting | Default | Notes |
|---|---|---|
| `ConnectionStrings__Hookline` | required | Npgsql connection string |
| `Hookline__AdminKey` | required | At least 32 characters. Creates tenants. |
| `Hookline__EncryptionKey` | required | 32 random bytes in base64: `openssl rand -base64 32` |
| `Hookline__MaxDatabaseConnections` | `20` | Per process. All instances together must stay below `max_connections` of the server. |
| `Hookline__AllowPrivateDestinations` | `false` | Turns off the SSRF protection. Never use it in production. |
| `Hookline__RunDispatcherInApi` | `false` | Runs a worker inside the API, for single-container hosting |
| `Hookline__MigrateOnStartup` | `false` | Applies migrations at startup, for single-container hosting |
| `Hookline__MaxEndpointsPerTenant` | `50` | |
| `Dispatcher__Concurrency` | `64` | Open requests per worker |
| `Dispatcher__PerEndpointConcurrency` | `8` | Open requests to one endpoint, per worker |
| `Dispatcher__PerTenantConcurrency` | `16` | Open requests for one tenant, per worker |
| `Dispatcher__RequestTimeout` | `00:00:15` | |
| `Dispatcher__LeaseDuration` | `00:01:00` | Must be longer than the request timeout |
| `Dispatcher__MaxAttempts` | `8` | With the default backoff, the last try is 4 to 8 hours after the first |
| `Dispatcher__BaseDelay`, `__Multiplier`, `__MaxDelay` | `5 s`, `4`, `6 h` | Backoff between attempts |
| `Dispatcher__CircuitFailureThreshold` | `10` | Failures in a row before an endpoint gets a break |
| `Dispatcher__CircuitCooldown` | `00:01:00` | Time between test requests to an endpoint on a break |
| `Dispatcher__MaxDeliveryAge` | `3.00:00:00` | How long a delivery can wait for a failing or paused endpoint |
| `Dispatcher__RetentionDays` | `30` | Counted from when the last delivery of a message finished |
| `RateLimit__PermitsPerSecond` | `200` | Per tenant, per API instance |
| `ForwardedHeaders__ForwardedForHeaderName` | `X-Forwarded-For` | The header your proxy puts the client address in |
| `Demo__PublicUrl` | off | Turns on the [public demo](#public-demo) |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | off | Standard OpenTelemetry variable. There are separate ones for metrics and traces. |

The app does not start if a required value is missing or a value is not valid.

`/health/live` and `/health/ready` do not need a key. Only your load balancer should be able to reach them.

If the API runs behind a reverse proxy, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`. Otherwise the rate limits see the
address of the proxy for every client. Do not set it if clients can also reach the API directly.

## Deploying

1. Run the API image with the argument `migrate`. It applies the migrations and exits.
2. Update the API. `/health/ready` checks the database. `/health/live` only checks that the process is running.
3. Update the workers. On `SIGTERM` they stop taking new work, finish the open requests and exit. Give them 30 seconds.

The containers need an init process. `compose.yaml` does this with `init: true`. On Kubernetes, set
`shareProcessNamespace: true` on the pod. Without it, a crashed .NET process can hang, and then the container is never
restarted.

Migrations run before the new code is live, so they also have to work with the previous version.

## Public demo

Set `Demo__PublicUrl` to the https address of the deployment, and visitors can open the dashboard without a key. Each one
gets a shop with three endpoints and some events, which is deleted after an hour. The API plays the receivers itself, under
`/demo/`.

Strangers use the demo, so it has limits. They apply to every tenant, so don't turn it on where you have real customers.

- Endpoints can only point at the demo itself.
- A request body can be at most 4 KB.

| Setting | Default | Notes |
|---|---|---|
| `Demo__MaxShops` | `20` | Shops that can exist at the same time |
| `Demo__ShopLifetime` | `01:00:00` | |
| `Demo__EventInterval` | `00:00:04` | Time between events in a new shop. They stop after 15 minutes. |
| `Demo__ShopsPerAddress` | `5` | Per hour |
| `Demo__ChangesPerShop` | `60` | Events, replays and endpoint changes in ten minutes |
| `Demo__PagesPerAddress` | `400` | Pages and files in ten minutes. A first visit loads about 45. |

The demo doesn't need `Hookline__AdminKey` or `Hookline__EncryptionKey`. If one is missing, the API makes a random key when
it starts and keeps it in memory. Nobody knows that admin key, so the admin routes can't be used. A restart ends the open
shops, and visitors have to open a new one.

One container with 512 MB of memory is enough. Besides the database connection, use these settings:

```
Hookline__RunDispatcherInApi=true
Hookline__MigrateOnStartup=true
Hookline__MaxEndpointsPerTenant=5
RateLimit__PermitsPerSecond=10
Dispatcher__MaxAttempts=3
Dispatcher__BaseDelay=00:00:02
Dispatcher__Multiplier=2
Dispatcher__RetentionDays=1
ASPNETCORE_FORWARDEDHEADERS_ENABLED=true
```

Run only one instance. The limits are counted in memory, so each instance would have its own.

## Monitoring

`docker compose --profile monitoring up` starts Prometheus with the rules in
[alerts.yml](../deploy/prometheus/alerts.yml). Set `OTLP_METRICS_ENDPOINT` in `.env` first. There is an example in `.env.example`.

| Metric | Meaning |
|---|---|
| `hookline_queue_oldest_due_seconds` | How late the oldest due delivery is. Look at this one first. |
| `hookline_queue_pending` | Deliveries that are not finished, including the ones waiting for a retry |
| `hookline_attempt_duration_seconds` | Request time and count, by `verdict` |
| `hookline_dispatch_lag_seconds` | Time between accepting an event and the first attempt |
| `hookline_deliveries_expired_total` | Deliveries that waited too long and were given up on |
| `hookline_leases_lost_total` | Results that were ignored because the worker was too slow. This should be zero. |

## Troubleshooting

### Deliveries are late

Check if the workers are busy. If they are, start more of them with `docker compose up -d --scale worker=4`. If they are not
busy, the problem is probably Postgres.

### One endpoint keeps failing

Its deliveries wait for up to three days. When the endpoint works again, they are sent automatically. Deliveries that were
already given up on can be sent again from the dashboard or with `POST /v1/deliveries/{id}/replay`.

### A signing secret was leaked

Call `POST /v1/endpoints/{id}/rotate-secret`. Requests are also signed with the old secret for another 24 hours, so the
receiver has time to switch.

### The encryption key is lost

The signing secrets cannot be recovered and the existing API keys stop working. Set a new encryption key, create new API
keys with `POST /v1/tenants/{id}/rotate-key` and add the endpoints again. Keep the encryption key in a secret manager, and
do not store its backup together with the database backup.
