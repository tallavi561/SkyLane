---
name: moculi-monitoring-integration
description: Wire this codebase's services into Moculi Monitor - send real logs and live process status, per environment (prod, staging, ...) with an API key, so they show up in the Architecture page and are searchable, instead of being registered manually through the UI.
---

# Moculi Monitor integration

You are setting up a codebase to report into a Moculi Monitor instance: a log/process
monitoring system with a custom search index, a live architecture graph (nodes +
connections), automatic health checks, and incidents opened by counting errors and outages.
Follow this document to wire the codebase's services in. Everything here is plain HTTP - no SDK
or client library to install, in any language.

**This document describes Moculi 3.7.2.** If you find a copy of it in a repository
already, compare that line with the version shown at the bottom of the Moculi sidebar; if they
differ, ask the person for a fresh copy (Settings -> Connect your services) before relying on it.

**Base URL** (the Moculi API gateway for this instance):

```
https://api.moculi.com
```

This is the gateway of the instance this skill was downloaded from. If the person running
this told you a different URL, use that instead. All paths below are relative to this base
URL. Read it from configuration (e.g. `MOCULI_URL`) rather than hard-coding it. If it is a
`localhost` address, it is only reachable from the machine Moculi runs on - services deployed
elsewhere need the URL the person exposes Moculi at; ask them.

## How Moculi organises the data: project, service, environment

- **Project** - the product being monitored and its team. Everything you send lands in one
  project.
- **Service** - one running component of the project (one node in the diagram), identified
  by its `serviceName`.
- **Environment** - where the services run: `prod`, `staging`, `dev`, ... Every project
  starts with `prod`; the project owner adds others in Moculi. Environment names are
  lowercase letters, digits and `-`.

Each environment is its own space - like a namespace in OpenShift - with its own copy of
everything:

| Separate per environment |
|---|
| The services (`serviceName`, `description`, `processName`) - the nodes of the diagram |
| The connections between them |
| Status (`UP`/`DOWN`/...), CPU, memory, last seen, the `probeUrl` and its health-check results |
| Logs, search results, incidents and the request flows Moculi learned |
| The team chat and the AI agent's view of the system |

So `payments-api` in prod and `payments-api` in staging are two separate nodes, each in its
own environment's diagram; people pick the environment under the project name in Moculi.
Consequences for you:

- Each environment registers its services and connections itself, with its own API key.
  A service that runs in prod and staging reports in both.
- Use **the same `serviceName` in every environment** where it is the same service, so people
  can compare them. Never encode the environment in it (`payments-api`, not
  `payments-api-staging`) - the API key already says which environment it is.
- Deleting or renaming a service in one environment does not touch the others.
- **One `serviceName` is one node, however many copies run.** Replicas of a service that
  report under the same name share that node: status, CPU and memory are whatever the last
  heartbeat said, and the node stays UP while any copy reports. Moculi can't show copies
  separately yet. Keep one name per service anyway - don't add a replica or host number to it.
- **Names come from the code, not from the UI.** If someone renames a node on the Architecture
  page, the next heartbeat under the old name creates the old node again. Rename the
  `serviceName` in the code (and in other services' `calls`) instead.

## API paths: `/api/v1` is the stable prefix

Every path in this document is shown as `/api/...`. **`/api/v1/...` is the same API under its
stable, versioned name** (`POST /api/v1/logs`, `POST /api/v1/process/heartbeat`, ...): same
keys, same rules, same answers. Prefer `/api/v1` in new code; `/api` keeps working.

## Authentication: one API key per environment

Every request below must carry an API key:

```
X-Api-Key: msk_...
```

A key belongs to **exactly one environment of one project**. The key alone decides where a
log or heartbeat goes - there is no `project` or `environment` field in the payloads, and
headers like `X-Project-Id` / `X-Environment` are ignored for key requests. To report into
staging instead of prod, use the staging key; nothing else changes.

- The project's owner creates keys in Moculi under **Settings -> Environments and keys**,
  choosing the environment for each. The owner can show or copy a key again later under Settings.
  **Ask the person running this for the key(s)** - one per environment the code is deployed
  to. Never invent one, and never reuse the prod key for another environment.
- Read the key from configuration, never hard-code or commit it. Recommended:
  `MOCULI_API_KEY` (and `MOCULI_URL`) as environment variables / secrets, set per deployment.
  Add them to the project's example config (`.env.example`, Helm values, etc.) with
  placeholder values, and make sure real values are git-ignored.
- **If `MOCULI_API_KEY` is not set, disable Moculi reporting quietly** (log locally only).
  This keeps local development, tests and CI from failing or polluting real environments.
  If the team wants local runs in Moculi too, the owner can create a `dev` environment and a
  key for it.
- A key can do exactly these things: `POST /api/logs` (and `/api/logs/batch`),
  `POST /api/process/heartbeat`, `POST /api/process/dashboards` (step 7) and
  `POST /api/process/flows` (step 8). It cannot read anything back.
- A key stops working when the owner revokes it or removes its environment (within about
  30 seconds). To rotate a key: the owner creates a new one, you deploy it, then the owner
  revokes the old one - both work at the same time during the switch.

**Responses to handle:**

| Status | Meaning | What the client should do |
|---|---|---|
| `202` | Accepted (logs, heartbeats) | - |
| `201` | Dashboard created / flow suggested | - |
| `200` | That dashboard already existed (its title was updated) / that flow was already known (left as it is) | - |
| `400` | Invalid body (e.g. missing `serviceName`, `rawMessage`, `status`, `logLevel`, or a `logLevel` outside 0-5) | A bug in the payload - log it locally once, don't retry that payload |
| `401` | Missing, unknown or revoked key | Pause sending; log one local warning that the Moculi key is invalid. Try again after the configuration changes, or every 10 minutes |
| `403` | The key was used for something other than the calls above | A bug - don't use the key for anything else |
| `413` | The request is over 2 MB (a batch: over 16 MB uncompressed) | Truncate the message, or split the batch; don't retry it as it is |
| `415` | A batch with a `Content-Encoding` other than gzip | Send gzip, or no `Content-Encoding` |
| `429` | Too many requests: a key may send up to 6,000 requests a minute (per project and environment, all its services together) | Wait the seconds in the `Retry-After` header (60) before sending again; keep queuing meanwhile and drop the oldest items if the queue fills up |
| `502` / `503` / `504` / timeout / network error | Moculi temporarily unavailable | Retry later with backoff; drop the oldest queued items if the queue fills up |

Give every call to Moculi a short timeout (5-10 seconds). A log retried after a timeout may
be stored twice; that is acceptable, never block on it.

## What to do

1. **Find the services/processes in this repo.** Each independently-run process (a web
   server, a worker, a cron job, a CLI daemon that stays up) is one "node" in Moculi.
   Pick a short, stable `serviceName` for each (e.g. `payments-api`, `email-worker`) -
   this name is the node's identity within the project, so keep it consistent across
   restarts and identical in every environment.

2. **Write (or update) a detailed README for each service**, at its root (e.g.
   `payments-api/README.md`). A reader landing on the repo - or on the service's node in
   Moculi - should understand what it is and how it fits in without reading its source.
   Cover, in this order:
   - **What it does** - a short paragraph: its purpose and responsibility, in plain
     language (not just "handles payments" - what requests/events it actually handles,
     what it owns).
   - **Its `serviceName`** - state the exact name you registered it under in Moculi, so the
     README and the Architecture page are never out of sync.
   - **Dependencies** - every database, queue, external API, and other internal service it
     calls or sends messages to, one line each. Match the internal services in this list to
     the `calls` you send in its heartbeat; if they drift apart, fix whichever one is wrong.
   - **Who calls it** - the other services that call this one or send it messages, if
     known (they list this service in their own `calls`).
   - **Flows it takes part in** - the request flows you suggest in step 8 that pass through
     it, one line each (e.g. `POST /checkout: web-frontend -> payments-api -> ledger`).
   - **Configuration** - every environment variable it reads (including `MOCULI_URL` /
     `MOCULI_API_KEY`), with a one-line meaning for each and whether it's required.
   - **Running it locally** - the exact commands (install, build, start), and anything it
     needs running alongside it (a local database, another service, env vars to set).
   - **Monitoring** - one line noting it reports to Moculi (heartbeats and/or logs), and
     where to look (Architecture / Search / Incidents / Dashboard pages) rather than
     duplicating that explanation.
   If a README already exists, don't rewrite what's already accurate - only add or fix
   what's missing or wrong, especially anything you just wired in (the `serviceName`,
   its connections, the Moculi config vars). Keep it current: when a later change to the
   service affects any of the sections above, update the README in the same change.

3. **Add the configuration**: `MOCULI_URL` and `MOCULI_API_KEY` for every service, read at
   startup, wired into each deployment environment the codebase has (look for existing
   per-environment config: `.env.*` files, Docker Compose, Kubernetes/Helm, CI deploy
   jobs, platform settings). Where you cannot set the real values, leave clearly marked
   placeholders and list them in your report.

4. **For each service, send a heartbeat on startup and then periodically** (every
   15-60 seconds is reasonable - pick an interval and set up a timer/scheduled task,
   whatever is idiomatic for this language/framework). **Every service needs heartbeats (or
   a probe, below): a service that only sends logs never appears on the Architecture page.**

   ```
   POST /api/process/heartbeat
   Content-Type: application/json
   X-Api-Key: msk_...

   {
     "serviceName": "payments-api",
     "status": "UP",
     "description": "Handles checkout and refunds",
     "calls": ["user-db", "email-worker"],
     "cpuPercent": 12.5,
     "memoryMb": 184
   }
   ```

   - `status` (required) is one of `UP`, `DEGRADED`, `DOWN`, `UNKNOWN`. Send `UP` as long
     as the process is healthy; if you can cheaply detect a degraded state (e.g. a
     dependency is failing but the service still partially works), send `DEGRADED`. A
     service that reports `DOWN` opens an incident (see "Incidents" below), so send it only
     when the service really can't do its job - not on a normal shutdown.
   - `description` is optional free text - one sentence on what the service does. A
     heartbeat without it keeps the last one.
   - `processName` is optional: the OS process / executable name, if useful.
   - `calls` is optional but **send it from every service**: the services (and databases,
     queues, external APIs) this one **calls or sends messages to** - only that direction,
     never the ones that call it. Each becomes an arrow from this service to that one on the
     Architecture page, so arrows always point from caller to callee. Use exactly the
     `serviceName`s you picked for the other services. Find them in the code: HTTP/gRPC
     clients, message publishers, database clients, configured base URLs.
     - It **adds** a missing edge (at most 50 new ones per heartbeat) and never removes
       one: removing or redirecting an edge is done by people on the Architecture page.
     - The caller lists the callee; the callee doesn't list the caller - its own `calls`
       already covers that direction.
     - For **messages through a broker** (Kafka, RabbitMQ, SQS, Redis streams...), the
       publisher lists the services that consume what it publishes, if the code shows
       which ones; otherwise it lists the broker (e.g. `orders-queue`) and each consumer
       lists the same broker name in its own `calls`.
   - `connections` is the older, undirected form of `calls` (an edge to each listed
     service, pointing from whichever service reported it first). Still accepted; prefer
     `calls` in new code, and replace `connections` with `calls` when you touch an existing
     integration.
   - `cpuPercent` and `memoryMb` are optional resource metrics - **include them in every
     heartbeat** so Moculi can show each service's load. Sample them cheaply at heartbeat
     time; a heartbeat without them clears the last values.
     - `cpuPercent`: the process's CPU use since the previous heartbeat, as a percent of
       **one** core (it may exceed 100 on several cores). Always compute it the same way:
       `(cpu time used since last sample) / (wall time since last sample) * 100`, from the
       process's own CPU time:
       - Node: `process.cpuUsage(previous)` (user + system, in microseconds).
       - Python: `time.process_time()` (seconds), with no extra dependency.
       - Java: `((com.sun.management.OperatingSystemMXBean) ManagementFactory.getOperatingSystemMXBean()).getProcessCpuTime()`
         (nanoseconds). Not `getProcessCpuLoad()`: that is a 0-1 share of the whole machine.
       - Go: `syscall.Getrusage(syscall.RUSAGE_SELF, &r)`, `r.Utime + r.Stime`.
       Skip the field on the first heartbeat, when there is no previous sample.
     - `memoryMb`: the process's resident memory (RSS) in megabytes:
       - Node: `process.memoryUsage().rss`.
       - Linux, any language: the `VmRSS` line of `/proc/self/status` (in kB).
       - Python elsewhere: `psutil.Process().memory_info().rss` only if psutil is already a
         dependency; otherwise omit the field.
       - Java: there is no portable RSS; use `/proc/self/status` on Linux and omit it
         elsewhere. Not `Runtime.totalMemory() - freeMemory()`: that is only the heap.
     Values must be numbers >= 0. If a number can't be read on some platform, omit that
     field rather than sending 0.
   - If neither a heartbeat nor a log arrives for 3 minutes, Moculi marks the node DOWN in
     that environment. A log counts as proof of life too, but only for a service that
     already sent a heartbeat. So a heartbeat every 15-60 seconds keeps a quiet service UP,
     and a restart that takes less than 3 minutes is not an outage.

   Alternative to heartbeats: if the service already exposes a health-check endpoint
   (e.g. `GET /health`), Moculi can poll that URL itself instead. Only a person on the team
   sets it, for security: an editor adds or edits the service on the Architecture page and
   fills in its health-check URL. A `probeUrl` sent in a heartbeat with an API key is
   ignored, and a heartbeat never clears a probe. In your report, list each service that has
   a health endpoint and its URL per environment, so the team can enter them.

   - The probe URL belongs to an environment: enter the staging URL in staging and the prod
     URL in prod.
   - Moculi polls it every 15 seconds with a `GET`, follows redirects, and sets `status`
     itself: a 2xx or 3xx answer is UP, anything else is DOWN, and so is no answer (5 seconds
     to connect, then 5 to answer).
   - Use a probe only when the health endpoint is reachable from the Moculi instance. Public
     addresses work; private ones (localhost, 10.x, 192.168.x, internal names) are refused unless
     whoever runs Moculi listed them in `MOCULI_ALLOWED_PRIVATE_TARGETS`, and the node then shows
     as UNKNOWN. Otherwise send heartbeats. Probe-only services have no CPU/memory metrics.

5. **Send logs** for anything you'd currently print/log to stdout or a log file -
   requests, errors, significant state changes:

   ```
   POST /api/logs
   Content-Type: application/json
   X-Api-Key: msk_...

   {
     "serviceName": "payments-api",
     "logLevel": 2,
     "ip": "10.0.4.12",
     "rawMessage": "POST /checkout 200 142ms"
   }
   ```

   - `serviceName`, `logLevel` and `rawMessage` are required. One log per request, at most
     2 MB (or many at once, see "Sending many logs in one request" below). A `rawMessage` longer than 32,768 characters
     is kept but cut, with a note saying how much was dropped. `serviceName`, `traceId` and
     `spanId` may be at most 128 characters and `ip` at most 64 (longer gets `400`).
   - `logLevel` is a number: `0` TRACE, `1` DEBUG, `2` INFO, `3` WARN, `4` ERROR,
     `5` FATAL. Anything else is refused (`400`). **ERROR and FATAL are what Moculi counts
     to open incidents**, so use them for real failures only. A single FATAL opens an
     incident at once, so keep it for "this service cannot go on" (it is about to exit,
     lost its database for good, corrupted data).
   - `ip` is optional (the client/request IP, when there is one).
   - `attributes` is optional: OpenTelemetry-style context as a flat JSON object of
     strings, for example `{"http.route": "/checkout", "http.status_code": "200",
     "user.id": "u-42"}`. At most 50 attributes, keys 1-64 characters, values at most 1 KB
     (numbers and booleans are kept as text; nested objects are refused). Over a limit the
     whole log is refused (`400`). Never put secrets or personal data you wouldn't log in them.
   - `timestamp` is optional (ISO-8601 UTC); set it when the log is written, so queued logs
     keep their real time. If omitted, the server stamps receipt time. A time more than 5
     minutes in the future is taken as now, and a log older than the 14-day retention is
     refused (`400`), so don't resend logs that old.
   - Don't put the environment in the message or the `serviceName` - the key already
     records it, and the Search page filters by the environment chosen under the project name.
   - **All logging must go through one dedicated `Logger` class** (or the language's
     equivalent: a module, a wrapper around the existing logging library) that this
     codebase uses everywhere instead of `print`/`console.log`/`System.out`. That single
     class is the only place that talks to Moculi: it exposes `trace/debug/info/warn/error/
     fatal` methods, stamps `serviceName`, level and timestamp, reads `MOCULI_URL` /
     `MOCULI_API_KEY`, and POSTs to `/api/logs`. If the codebase already has a logging
     library, build the `Logger` as a thin wrapper/transport on top of it and replace
     direct `print`/`console` calls with it. Do not scatter raw `fetch`/`POST` calls
     through the business logic. The heartbeat sender should share its config and HTTP
     client.
   - The `Logger` must send asynchronously: calls only push onto a bounded in-memory queue,
     and a background worker drains it, preferably in batches (below; sending several requests
     concurrently is fine). It
     must never block or throw into request handling. Always also write locally (stdout),
     so nothing is lost if Moculi is unreachable. Follow the response table above
     (back off on 5xx/network errors, pause on 401).
   - **Sending many logs in one request.** A busy service should gather what was logged in
     the last ~100 ms and send it together - a key may make 6,000 requests a minute, and
     batching keeps a busy service far below that:

     ```
     POST /api/v1/logs/batch
     Content-Type: application/json
     X-Api-Key: msk_...

     {
       "logs": [
         {"serviceName": "payments-api", "logLevel": 2, "rawMessage": "POST /checkout 200 142ms"},
         {"serviceName": "payments-api", "logLevel": 4, "rawMessage": "charge failed: card declined"}
       ]
     }
     ```

     - 1-1,000 logs, each exactly like a body of `POST /api/logs`.
     - Compress the body with gzip and send `Content-Encoding: gzip` (logs shrink about
       tenfold). The request may be at most 2 MB as sent, and 16 MB once uncompressed.
       Any other `Content-Encoding` gets `415`.
     - The answer is `202` with `{"accepted": 2, "rejected": [{"index": 1, "status": 400,
       "message": "..."}]}`: each log is checked on its own, so one bad log never costs the
       rest. Don't resend a log rejected with `400`; resend one rejected with `503` (Moculi's
       queue filled partway) after a second. `503` for the whole request means nothing was
       taken: resend it all after `Retry-After`.
     - A Moculi older than this endpoint answers `404`: send logs one by one instead.
   - **The `Logger`'s own calls to Moculi must never be logged or traced** - not by it, and
     not by any HTTP client instrumentation the codebase has. Otherwise every log produces
     another log, without end.
   - **Every incoming request must be logged through that `Logger`** (and therefore sent
     to Moculi): add one HTTP middleware/filter/interceptor per service that logs method,
     path, status code and duration (e.g. `POST /checkout 200 142ms`), including the client
     `ip`: 2xx/3xx at INFO, 4xx at WARN, 5xx at ERROR. A 4xx is the caller's mistake, not
     a failure of this service - logging it as ERROR would open incidents for nothing. Skip
     health-check paths (`/health` and the like), which only add noise. Also log every
     outbound call this service makes to another service in its `calls` (same format, plus
     the target, e.g. `-> ledger POST /entries 201 35ms`), so traffic between services shows
     up on both sides.
   - **Messages count as calls too.** When a service publishes a message (Kafka, RabbitMQ,
     SQS, Redis streams...), log one INFO line naming the topic/queue (`publish
     orders.created`); when a consumer handles one, log one line with the outcome and
     duration, like a request (`consume orders.created ok 80ms`, ERROR when it fails).
   - **Correlate every request with a `traceId`** so Moculi can show "everything that
     happened for this one request" across services, and learn which services each kind of
     request should reach (see "Request flows" below). In the request-logging middleware:
     1. Read the incoming `X-Trace-Id` header; if it is missing, generate a new random
        id (a UUID, or 16+ hex chars) - this is the request's `traceId`.
     2. Generate a fresh short `spanId` (8+ hex chars) for this service's handling of the
        request.
     3. Keep both in request-scoped context (async-local storage, `contextvars`,
        `ThreadLocal`/MDC, Go `context.Context`...) so the `Logger` can attach `traceId`
        and `spanId` automatically to every log written during that request - business
        code should not pass them around by hand.
     4. On every outbound call to another service, send `X-Trace-Id: <traceId>`. The
        downstream service's middleware (step 1) then continues the same trace. On every
        published message, put the `traceId` in a message header/attribute named
        `X-Trace-Id` (Kafka header, AMQP header, SQS message attribute...); the consumer
        reads it there exactly as in step 1, so a request and the work its messages cause
        are one trace.
     5. Put them in the log payload as optional `traceId` / `spanId` fields:
        `{"serviceName":"payments-api","logLevel":2,"rawMessage":"POST /checkout 200 142ms","traceId":"3f2a...","spanId":"9c1d..."}`.
     Logs outside any request (startup, background jobs) simply omit both fields. Don't
     put the traceId inside `rawMessage` - use the dedicated fields. A trace is only
     visible inside one environment, which is normal: a request doesn't cross from staging
     into prod.
   - Never send the `X-Api-Key` header to anything other than Moculi, and never log it.
   - **What you log can be read by the team and by an AI model.** The project's AI agent
     reads logs to answer questions and investigate incidents, so they are sent to the AI
     provider the project owner chose. Never put secrets, tokens, passwords, full
     request/response bodies or personal data in `rawMessage`. A client IP is personal data
     too: send it only where the team needs it.

6. **Double-check the `calls` lists against each other.** Every outbound HTTP/gRPC client
   and message publisher you found should appear in some service's `calls`, and every
   name in a `calls` list must be a `serviceName` you actually use (or a database / queue /
   external API you mean as its own node). Each environment has its own diagram, so lists
   may differ between environments when the deployments really differ (e.g. a service that
   only exists in staging). When in doubt about a target, leave it out: a missing arrow is
   better than a wrong one.

7. **Ask for the dashboards you think are worth watching.** A dashboard is a saved view on
   the Dashboard page: either the whole environment, or one specific service, each showing
   that scope's live status and a chart of CPU, memory or errors per minute. You don't
   build the chart yourself - just declare which ones you want and Moculi creates them:

   ```
   POST /api/process/dashboards
   Content-Type: application/json
   X-Api-Key: msk_...

   {
     "scope": "SERVICE",
     "serviceName": "payments-api",
     "title": "payments-api"
   }
   ```

   - `scope` (required) is `"ENVIRONMENT"` (the whole environment this key belongs to - no
     `serviceName`) or `"SERVICE"` (one specific service - `serviceName` required, must be
     one of the `serviceName`s you're reporting under). There is no third scope: a
     "process" dashboard *is* a service dashboard here - a service's heartbeat already
     **is** its process state, so watching one process means watching one service.
   - `title` is optional; a sensible default is used if left out.
   - This call is **idempotent**: asking again for the same `(scope, serviceName)` updates
     the existing dashboard's title instead of creating a duplicate (`200` instead of `201`),
     so it's safe to run on every integration/deploy rather than tracking "did I already ask
     for this one".
   - A reasonable default: one `ENVIRONMENT` dashboard for the overall picture, plus one
     `SERVICE` dashboard for any service whose resource use is worth watching on its own
     (high traffic, known to be CPU/memory-heavy, or one you're actively tuning) - not
     necessarily every single service, which would just be noise.
   - These are **recommendations, not decisions**: Moculi marks every dashboard you create
     this way as suggested by the integration agent (not written by the person), and the
     project's own people can delete any of them at any time, or create their own
     dashboards freely (any scope, any title, whenever they want) regardless of what you
     asked for here. Don't treat "ask for the dashboards you think are worth watching" as
     something that needs their approval first - just ask, and let them prune or add to it
     afterwards.

8. **Suggest the request flows the code knows about.** You have just read the code, so you
   know paths Moculi would otherwise need hundreds of traces to learn - and rare but important
   ones (a refund, a nightly export) it may never learn. For each such path, tell Moculi that a
   request entering one service should reach another:

   ```
   POST /api/process/flows
   Content-Type: application/json
   X-Api-Key: msk_...

   {
     "entryService": "web-frontend",
     "routeExample": "POST /checkout 200",
     "targetService": "ledger",
     "maxSeconds": 10
   }
   ```

   - `entryService` and `targetService` (required, different) are `serviceName`s. One call
     per pair: `web-frontend -> payments-api -> ledger` is two flows, `web-frontend ->
     payments-api` and `web-frontend -> ledger`.
   - `routeExample` (optional) is one example of the first log line the entry service writes
     for that kind of request, exactly as its request-logging middleware writes it
     (`POST /checkout 200`). Moculi turns numbers and ids in it into placeholders, so one
     example stands for the whole route. Leave it out to mean every request entering there.
   - `maxSeconds` (optional, 1-3600, default 30): how long the whole path may take.
   - Only flows that **must** happen: payment must reach the ledger. Not "may" (a cache
     miss that sometimes reaches the database) - a broken flow opens an incident.
   - These are **suggestions**: they appear on the Flows page marked as an agent suggestion
     and are checked only after the team approves them. Asking again for the same flow is
     safe (`200`) and never changes what the team decided or tuned, so it can run on every
     deploy. Nothing is read back.

9. **Report back to the person running this** what you set up:
   - which services got heartbeats (and whether they report `cpuPercent`/`memoryMb`), and
     which got probe URLs instead;
   - what each service lists in `calls`, and which flows you suggested and why - reminding
     them to approve the ones they agree with on the Flows page;
   - where each service's README lives and what you wrote or changed in it;
   - where the `Logger` class lives, where the request-logging middleware was added, and
     how the `traceId` is propagated between services;
   - which dashboards you asked for and why - note that these are only suggestions, shown
     as such in Moculi, and the person is free to delete any of them or create their own;
   - which environments you wired, which config variables (`MOCULI_URL`, `MOCULI_API_KEY`)
     each deployment needs, and where they still have to put real keys - reminding them
     to create one key per environment under Settings -> Environments and keys;
   - that they should check the arrows on the Architecture page (any edge that older
     `connections` created may point the wrong way) and flip those;
   - how to verify: pick the environment under the project name in Moculi, then check the
     Architecture, Search, Incidents and Dashboard pages;
   - that the project owner can connect this codebase's GitHub repository under
     Settings -> Repository, so the Moculi AI agent in the project chat can read the code
     alongside the logs and services you just wired up. Only public repositories work.

## What Moculi does with what you send

**Incidents.** Moculi checks every minute, by counting (no AI), and opens an incident when:
- a service logs at least 5 ERROR/FATAL in 5 minutes **and** at least 3 times its own normal
  amount (its average over the previous day);
- a service logs a single FATAL;
- a service that was alive in the last day is DOWN (it reported `DOWN`, its probe failed, or
  nothing arrived for 3 minutes);
- a request flow the team approved breaks too often (below).

An incident closes by itself after a quiet window, and opening and closing are posted in the
environment's team chat. The team can change the thresholds or mute a service under
Incidents -> Alert rules, and record the cause and fix in the incident library, so the next
similar incident shows what solved it.

**Request flows.** From the `traceId`s, Moculi learns which services each kind of request
reaches: when at least 30 requests entering the same service reach another one in 90% of the
cases, it suggests that as a flow. The flows you suggest in step 8 join those suggestions.
Nothing is checked until the team approves a suggestion, and checking needs trace ids: without
them a flow can't be followed.

**Retention.** Logs are kept 14 days, CPU/memory history 3 days. The diagram, the incidents
and their reviews stay.

**What Moculi can't see yet** - so don't build workarounds that pretend otherwise:
- disk usage, and custom metrics: only CPU and memory are collected;
- network traffic between services: only what services report themselves;
- each copy of a replicated service separately;
- which version or commit of a service is running;
- databases and queues, unless a service reports on them;
- private repositories: the agent reads public GitHub repositories only;
- anything outside Moculi: incidents are posted in the team chat and as push notifications to
  the team's devices, but no email, SMS or phone alerts yet, and no access to restart, roll
  back or scale anything.

## What NOT to do

- Don't add a dependency/SDK for this - it's a few HTTP calls.
- Don't send heartbeats or logs from code that isn't actually part of a long-running
  service (e.g. one-off scripts, build tooling, tests).
- Don't hard-code or commit API keys, and don't share one key between environments.
- Don't put the environment name into `serviceName` - the same service must keep the same
  name everywhere - and don't add a replica or host number to it.
- Don't invent a `serviceName` that doesn't match what you listed in another service's
  `calls` (or a flow) - names must match exactly (case-sensitive) for edges to connect.
- Don't log ERROR for a client's mistake (4xx): errors open incidents.
- Don't block application startup or request handling waiting on these HTTP calls - fire
  heartbeats/logs asynchronously and swallow (log locally, don't crash) failures, since
  Moculi being unreachable should never take the monitored service down with it.
