# Design

When the API answers 202, the event is saved. After that it either reaches every subscribed endpoint, or it ends up in the
list of failed deliveries, where someone can look at it and send it again. This page explains how that works.

## What happens to an event

```mermaid
sequenceDiagram
    participant App as Your app
    participant API
    participant DB as Postgres
    participant W as Worker
    participant R as Receiver
    App->>API: POST /v1/messages
    API->>DB: insert message + one delivery per endpoint (one statement)
    API-->>App: 202 Accepted
    W->>DB: claim due deliveries (SKIP LOCKED + lease)
    W->>R: signed POST
    R-->>W: 200, 500 or no answer
    W->>DB: record the attempt, then finish or reschedule (only if the lease is still valid)
```

## Postgres as the queue

One SQL statement writes the message and its deliveries. With a separate broker, the app could crash after writing one and
before writing the other. The usual fix for that is an outbox table, and at that point the queue is in Postgres anyway.

Workers claim rows with `FOR UPDATE SKIP LOCKED`, so they do not wait for each other. There is a partial index on pending
rows only. Claiming stays fast when there is a lot of old data.

The downside is that everything goes through one Postgres primary, and that limits the throughput. If that ever becomes a
problem, the next step would be to partition by tenant.

## Leases

When a worker claims a delivery, it moves `next_attempt_at` 60 seconds ahead and writes a random token to the row. If the
worker dies, the delivery becomes due again after those 60 seconds. There is no cleanup job.

A worker can also hang for a while and continue after another worker has taken over its delivery. To handle that, results
are saved with `WHERE lease_token = @token`. The slow worker has an old token, so its update changes nothing.

Attempts are counted when the delivery is claimed. If a delivery crashes the worker every time, it still runs out of
attempts at some point.

If the database connection drops while a result is being saved, the worker tries to save it a few more times. Otherwise the
webhook would be sent twice.

All times come from the database clock, so it does not matter if the clocks on the workers are off.

## Duplicates

If a worker dies after the receiver got the request but before the result was saved, the webhook is sent again. This cannot
be avoided over HTTP. Every request has a `webhook-id` that stays the same, so the receiver can skip duplicates.

Requests to the API are different. If an app repeats a request with the same `Idempotency-Key`, it gets the original
message back. This is enforced by a unique index, so it also works when both requests arrive at the same time.

## Slow and broken endpoints

| What Hookline does | Problem it solves |
|---|---|
| Tenants take turns, then endpoints, oldest first | One big backlog would delay everyone else |
| Limit on open requests per endpoint | One hanging receiver could use every slot |
| Limit on open requests per tenant | A tenant with 50 endpoints could use every slot |
| Circuit breaker that sends one test request after each break | A server that is starting up again would get flooded |
| Backoff with jitter | All retries would go out in the same second |

Deliveries that wait for a broken endpoint do not use up attempts. After three days they are given up on, even if the
endpoint is paused. This way nothing stays pending forever.

## Blocking internal addresses

Customers choose the URLs, so someone could enter an address inside the network where Hookline runs. This attack is called
SSRF. Checking the URL when it is saved is not enough, because the DNS record can change later.

Hookline looks up the name when it opens the connection, checks the IP address and connects to that same address. Private,
loopback, link-local, carrier-grade NAT and IPv4-in-IPv6 ranges are refused. It does not follow redirects or use a proxy,
because both could get around the check.

The error for a blocked address is the same as for a name that does not exist. With a different error, a customer could find
out which internal host names exist.

## Keys and secrets

| Secret | Stored as | Reason |
|---|---|---|
| Tenant API keys | SHA-256 hash | They are only compared. They have 256 random bits, so a slow password hash is not needed. |
| Signing secrets | AES-256-GCM | They have to be readable to sign requests. The encryption includes the endpoint id, so a secret copied to another row does not work. |

An API key ends with a short tag that only the server can calculate. A made-up key is rejected without a database query, so
guessing keys does not put load on the database.

Signatures use the [Standard Webhooks](https://www.standardwebhooks.com) format, and there are libraries for that. After a
secret is changed, requests are signed with both the old and the new secret for 24 hours. During that time the secret cannot
be changed again, because receivers may still use the old one.

## EF Core and SQL

Most reads and writes use EF Core, and so do the migrations. Accepting messages, claiming deliveries and saving results are
written in SQL. Those three depend on how rows are locked, and that should be visible in the code.

## Known limits

- The order of events is not guaranteed. A retry can arrive after a newer event. If the order is important, the receiver
  should compare timestamps.
- Rate limits are per API instance. With two instances, a tenant can send twice as much.
- Claiming looks at every enabled endpoint. That is fine for thousands of endpoints. For hundreds of thousands there should
  be a separate table of endpoints with work to do.
- Deleting an endpoint also deletes its history. Pause it if you want to keep the history.
