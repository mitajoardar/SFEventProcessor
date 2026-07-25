# EventProcessor

EventProcessor (assembly/namespace: `LoanEventProcessor`) is a small,
single-purpose .NET console worker that bridges two Salesforce Platform Event
channels:

```
Salesforce (LoanEligibilityRequest__e) --subscribe--> EventProcessor --process--> EventProcessor --publish--> Salesforce (LoanEligibilityResponse__e)
```

It subscribes to an **incoming** Platform Event (a loan eligibility request
raised by a Salesforce Flow/Apex process), runs a deterministic business
rules engine against the payload (credit score + debt-to-income ratio), and
publishes an **outgoing** Platform Event with the assessment result back into
the same Salesforce org via the REST API.

It is designed to run as **one always-on, single-replica process** (a
long-lived subscription, not a request/response API), typically inside a
Docker container on Azure Container Apps.

There is no test project, no web API, no database - this is a minimal
streaming ETL worker: subscribe -> map -> validate -> evaluate -> publish ->
checkpoint.

## Why zero third-party CometD/Salesforce SDK

`CometDClient` is a hand-rolled Bayeux protocol client, and `JwtBearerAuthClient`
hand-rolls the OAuth2 JWT Bearer flow. This is a deliberate trade-off: fewer
unknowns to trust, and nothing to go stale or get abandoned upstream. Don't
introduce a CometD/EMP-connector NuGet package to replace this without being
asked.

## Configuration

All configuration is environment-variable driven through `Config.FromEnvironment()`.
There is no `IConfiguration`/`appsettings.json` binding for Salesforce or
business settings - `appsettings.json` only carries the `Logging` section,
and even that section is inert, since logging goes through the hand-rolled
`SimpleConsoleLogger<T>` rather than Microsoft.Extensions.Logging's console
provider.

| Variable | Required? | Default | Notes |
|---|---|---|---|
| `SF_LOGIN_URL` | no | `https://login.salesforce.com` | |
| `SF_USERNAME` | **yes** | - | |
| `SF_CLIENT_ID` | **yes** | - | Connected App consumer key |
| `SF_CLIENT_SECRET` | no | `null` | present for OAuth flows not currently implemented |
| `SF_AUTH_MODE` | no | `"jwt"` | only `"jwt"` is actually implemented |
| `SF_JWT_PRIVATE_KEY_PATH` | conditionally required | - | required when `SF_AUTH_MODE=jwt` |
| `SF_JWT_PRIVATE_KEY_PASSWORD` | no | `null` | `.pfx` password |
| `INCOMING_EVENT_CHANNEL` | no | `/event/Loan_Management__e` | CometD channel |
| `OUTGOING_EVENT_OBJECT` | no | `LoanEligibilityResponse__e` | sObject API name for publish |
| `VALID_EMPLOYMENT_STATUSES` | **yes** | - | comma-separated, case-insensitive set |
| `VALID_LOAN_TENURES` | no | `12,24,36,48,60` | comma-separated, case-insensitive set |
| `REPLAY_STORE_PATH` | no | `.replay-id.json` | resolved to an absolute path at startup |

`ApiVersion` (`"60.0"` default) has no corresponding environment variable -
it can only be changed by editing the default in `Models/Config.cs`.

Copy `.env.example` to `.env` and fill in the values for local development;
`.env` is loaded once, at the very top of `Program.cs`, via DotNetEnv.

## Running locally

```bash
dotnet run --project EventProcessor
```

## Docker

```bash
docker build -t event-processor .
docker run --env-file .env event-processor
```

> **Known issue**: the Dockerfile's `COPY`/`WORKDIR` lines and `ENTRYPOINT`
> reference `EventProcessor.csproj`/`EventProcessor.dll`, while the actual
> project file is `LoanEventProcessor.csproj`. This mismatch is reproduced
> here exactly as documented in the project's own architecture notes rather
> than silently corrected - fix the paths before relying on this build.

## Azure Deployment

Target: **Azure Container Apps**, `--min-replicas 1 --max-replicas 1`,
`--ingress disabled`. This is load-bearing, not incidental: a CometD
subscription is a single stateful long-poll connection - running more than
one replica would create duplicate, competing subscriptions to the same
channel. Never scale this service out without first redesigning subscription
ownership and replay-checkpoint concurrency.

```bash
az containerapp create \
  --name event-processor \
  --resource-group <resource-group> \
  --environment <container-apps-environment> \
  --image <registry>/event-processor:latest \
  --min-replicas 1 \
  --max-replicas 1 \
  --ingress disabled \
  --secrets sf-client-secret=<value> jwt-key-password=<value> \
  --env-vars \
    SF_LOGIN_URL=https://login.salesforce.com \
    SF_USERNAME=<username> \
    SF_CLIENT_ID=<consumer-key> \
    SF_CLIENT_SECRET=secretref:sf-client-secret \
    SF_AUTH_MODE=jwt \
    SF_JWT_PRIVATE_KEY_PATH=/certs/server.pfx \
    SF_JWT_PRIVATE_KEY_PASSWORD=secretref:jwt-key-password \
    VALID_EMPLOYMENT_STATUSES=Salaried,Self-Employed,Business Owner
```

Secrets (`SF_CLIENT_SECRET`, the JWT `.pfx` password) are passed via
Container Apps `--secrets` + `secretref:` env var indirection, not plain
`--env-vars`.

### Production hardening (future work, not current state)

- JWT-only auth via Key Vault + managed identity
- Durable replay store (e.g. Azure Table Storage) - the current file-based
  `ReplayStore` does not survive a container restart
- Dead-letter path for events that repeatedly fail to publish
- Application Insights
- Subscription-health alerting

None of the above is implemented today - do not assume it is present.

## Architecture

See [`SKILLS.md`](../SKILLS.md) in the repository root for the full
architecture reference, class responsibilities, retry strategy, and the
lending policy encoded in `EligibilityEngine`.
