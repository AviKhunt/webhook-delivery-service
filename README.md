# Hookline

[![CI](https://github.com/AviKhunt/webhook-delivery-service/actions/workflows/ci.yml/badge.svg)](https://github.com/AviKhunt/webhook-delivery-service/actions/workflows/ci.yml)

Hookline is a webhook delivery service written in C# on .NET 10. It uses Postgres for both the data and the queue.

An app sends an event to the API once. Hookline signs it and sends it to every endpoint that is subscribed to that event.
If an endpoint is down, Hookline tries again later, for up to three days. If that does not work, the delivery is marked as
"Gave up" in the dashboard. You can open it there, see every attempt and send it again.

**Live demo: <https://hookline-demo.up.railway.app>**

There is no sign-up. You get a small shop of your own with live events, and it is deleted after an hour.

![Hookline dashboard with one failed delivery open](docs/dashboard.png)

## Running it

You need Docker.

```bash
git clone https://github.com/AviKhunt/webhook-delivery-service.git
cd webhook-delivery-service
scripts/demo.sh
```

The script starts Postgres, the API, two workers and a simulator. The simulator is a fake shop with three endpoints. One
works, one keeps restarting and one is always broken, so there are real failures to look at.

At the end the script prints an API key. Open <http://localhost:8080> and paste it in. The first deliveries show up as
"Gave up" after about two minutes. The API reference is at <http://localhost:8080/docs>.

To stop everything and delete the data:

```bash
docker compose -f compose.yaml -f compose.demo.yaml down --volumes
```

## Features

- An event and all of its deliveries are saved in one SQL statement, so an accepted event is not lost.
- If a worker crashes, another worker takes over its deliveries when their 60-second lease runs out.
- Failed deliveries are retried with exponential backoff and jitter. `Retry-After` is respected.
- After 10 failures in a row an endpoint gets a break. Hookline then tests it with one request a minute until it answers.
- There is a limit on open requests per endpoint and per customer, so one slow endpoint cannot block everyone else.
- Requests are signed in the [Standard Webhooks](https://www.standardwebhooks.com) format. After you change a secret, the
  old one keeps working for 24 hours.
- Private and internal IP addresses are blocked. The check runs when the connection is opened, because DNS can change
  after a URL is saved.
- Sending the same request twice with the same `Idempotency-Key` creates only one event.

## How it works

```mermaid
flowchart LR
    app[Your app] -->|POST /v1/messages| api[API]
    dashboard[Dashboard] --> api
    api --> db[(Postgres)]
    db -->|SKIP LOCKED + lease| worker1[Worker]
    db --> worker2[Worker]
    worker1 -->|signed POST| receivers[Customer endpoints]
    worker2 --> receivers
```

I used a Postgres table as the queue and did not add a message broker. This way the event and its deliveries are always
saved together. The other decisions, and the things this project does not handle, are in [docs/design.md](docs/design.md).

| Project | What is in it |
|---|---|
| `src/Hookline.Core` | Signing, retry rules and IP address checks. No I/O. |
| `src/Hookline.Infrastructure` | Database, queue, sending and metrics |
| `src/Hookline.Api` | The HTTP API. It also serves the dashboard. |
| `src/Hookline.Worker` | Sends the webhooks. You can run several. |
| `src/Hookline.Dashboard` | Blazor WebAssembly dashboard. It only uses the public API. |
| `tools/Hookline.Simulator` | The fake shop and the load test |

## Load test

This sends 5,000 events to four endpoints and checks that all 20,000 webhooks arrive with a valid signature:

```bash
scripts/demo.sh load --events 5000
```

Results on an M3 Pro laptop with everything in Docker:

| | Normal run | One of two workers killed after 3 s |
|---|---|---|
| Events accepted | 5,000 in 2.0 s | 5,000 in 2.4 s |
| Webhooks delivered | 20,000 in 6.6 s | 20,000 in 63.5 s |
| Lost | 0 | 0 |
| Sent twice | 0 | 0 |
| Bad signatures | 0 | 0 |

The second run is slow because the other worker has to wait 60 seconds before it can take over from the dead one. Everything
runs on one machine, so the numbers do not include any real network time.

## Using the API

```bash
# Create a tenant with the admin key from .env. The response contains its API key.
curl -X POST localhost:8080/v1/tenants \
  -H "Authorization: Bearer $HOOKLINE_ADMIN_KEY" -H "Content-Type: application/json" \
  -d '{"name": "Acme"}'

# Add an endpoint. The response contains its signing secret, which is only shown once.
curl -X POST localhost:8080/v1/endpoints \
  -H "Authorization: Bearer $API_KEY" -H "Content-Type: application/json" \
  -d '{"url": "https://example.com/webhooks", "eventTypes": ["order.created"]}'

# Send an event.
curl -X POST localhost:8080/v1/messages \
  -H "Authorization: Bearer $API_KEY" -H "Content-Type: application/json" \
  -H "Idempotency-Key: order-1001" \
  -d '{"eventType": "order.created", "payload": {"orderId": 1001}}'
```

### Checking a signature

The receiver can use any [Standard Webhooks library](https://github.com/standard-webhooks/standard-webhooks). Without a
library, it looks like this in C#:

```csharp
static bool IsGenuine(IHeaderDictionary headers, string body, string secret)
{
    if (!long.TryParse(headers["webhook-timestamp"], out var sentAt)
        || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - sentAt) > 300)
    {
        return false; // Older than 5 minutes, so it could be a replay.
    }

    var key = Convert.FromBase64String(secret["whsec_".Length..]);
    var signed = Encoding.UTF8.GetBytes($"{headers["webhook-id"]}.{sentAt}.{body}");
    var expected = Encoding.UTF8.GetBytes("v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed)));

    // There are two signatures for 24 hours after a secret is changed.
    return headers["webhook-signature"].ToString().Split(' ')
        .Any(signature => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(signature), expected));
}
```

A webhook can arrive twice, for example when a worker dies right after sending it. Use `webhook-id` to skip the second
one.

## Development

You need the .NET 10 SDK. The integration tests start a real Postgres, so they also need Docker.

```bash
dotnet build
dotnet test
```

GitHub Actions runs the tests on every push. It also checks the formatting, looks for vulnerable packages, checks that the
migrations are up to date and runs a small load test on the containers.

All settings, deployment steps and monitoring are in [docs/operations.md](docs/operations.md).

## License

[MIT](LICENSE)
