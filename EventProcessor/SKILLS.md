# SKILLS.md
> Internal reference for AI coding agents (and humans) contributing to the
> **EventProcessor** repository. This document describes the architecture,
> conventions, and implementation approach **as they currently exist in the
> code** — it is descriptive, not prescriptive. It does not propose changes.
> When adding features, follow the patterns documented here so new code is
> indistinguishable in style from the existing code.

---

## 1. Project Overview

EventProcessor (assembly/namespace: `LoanEventProcessor`) is a small, single-purpose
.NET console worker that bridges two Salesforce Platform Event channels:

```
Salesforce (LoanEligibilityRequest__e) --subscribe--> EventProcessor --process--> EventProcessor --publish--> Salesforce (LoanEligibilityResponse__e)
```

It subscribes to an **incoming** Platform Event (a loan eligibility request
raised by a Salesforce Flow/Apex process), runs a deterministic business rules
engine against the payload (credit score + debt-to-income ratio), and
publishes an **outgoing** Platform Event with the assessment result back into
the same Salesforce org via the REST API.

It is designed to run as **one always-on, single-replica process** (a
long-lived subscription, not a request/response API), typically inside a
Docker container on Azure Container Apps.

The project has **no test project, no web API, no database** — it is a
minimal streaming ETL worker: subscribe → map → validate → evaluate → publish
→ checkpoint.

---

## 2. Solution Architecture

```mermaid
flowchart LR
    subgraph Salesforce Org
        SFIn["/event/LoanEligibilityRequest__e/"]
        SFOut["LoanEligibilityResponse__e"]
    end

    subgraph EventProcessor [EventProcessor process]
        Auth[JwtBearerAuthClient]
        Sub[CometDClient]
        Pipe[LoanEventPipeline]
        Map[LoanEventMapper]
        Val[LoanEventValidator]
        Elig[EligibilityEngine]
        Pub[PublishClient]
        Replay[ReplayStore]
    end

    Auth -- "access token + instance URL" --> Sub
    SFIn -- "Bayeux long-poll" --> Sub
    Sub -- "JsonObject message" --> Pipe
    Pipe --> Map --> Val --> Elig
    Pipe -- "(LoanEligibilityRequest, ProcessingResult)" --> Pub
    Pub -- "REST POST" --> SFOut
    Pipe -. "on success" .-> Replay
    Replay -. "startReplayId" .-> Sub
```

The whole program is written as **top-level statements in `Program.cs`** —
there is no `Startup.cs`, no generic `Host.CreateApplicationBuilder`, and no
`BackgroundService`/`IHostedService`. Despite using the
`Microsoft.NET.Sdk.Worker` SDK and referencing
`Microsoft.Extensions.Hosting`, the project does **not** use the generic
host — this is a deliberate simplification for a single-purpose process, not
an oversight. Do not "fix" this by introducing `IHostedService` unless
explicitly asked; it would change the shutdown/cancellation model that
`Console.CancelKeyPress` + `CancellationTokenSource` currently provides.

### Runtime sequence

```mermaid
sequenceDiagram
    participant P as Program.cs
    participant A as JwtBearerAuthClient
    participant C as CometDClient
    participant Pipe as LoanEventPipeline
    participant Pub as PublishClient
    participant R as ReplayStore

    P->>A: LoginAsync()
    A-->>P: SalesforceSession(AccessToken, InstanceUrl)
    P->>C: ActivatorUtilities.CreateInstance (http, instanceUrl, token, apiVersion)
    P->>C: InitializeAsync() / HandshakeAsync()
    P->>R: Get() startReplayId
    P->>C: SubscribeAsync(channel, startReplayId)
    P->>C: ConnectLoopAsync(channel, R.Get, onEvent)
    loop every delivered message
        C->>Pipe: onEvent(JsonObject message)
        Pipe->>Pipe: Map -> Validate -> Evaluate
        Pipe->>Pub: PublishResultAsync(session, loanEvent, result)
        Pub-->>P: (throws on exhausted retries)
        Pipe->>R: Set(loanEvent.ReplayId)
    end
```

---

## 3. Folder Structure

```
EventProcessor.slnx                    solution (single project, .slnx format)
EventProcessor/
├── LoanEventProcessor.csproj          Worker SDK, net10.0
├── Program.cs                         composition root, top-level statements
├── SimpleConsoleLogger.cs             hand-rolled ILogger<T>, no MEL console provider
├── appsettings.json / .Development.json   Logging section only (unused for Salesforce config)
├── .env / .env.example                Salesforce + business config (DotNetEnv)
├── .replay-id.json                    runtime checkpoint file (git-ignored data, not code)
├── Dockerfile                         multi-stage build → dotnet/runtime:10.0
├── Properties/launchSettings.json
├── Authentication/
│   ├── ISalesforceAuthClient.cs
│   └── JwtBearerAuthClient.cs         also declares `SalesforceSession` record
├── Subscriber/
│   ├── IEventSubscriber.cs            abstraction for subscription transports
│   └── CometDClient.cs                the only current implementation
├── Publisher/
│   └── PublishClient.cs
├── Persistence/
│   └── ReplayStore.cs
├── Processing/
│   ├── LoanEventMapper.cs
│   ├── LoanEventValidator.cs          also declares `ValidationResult` record
│   ├── EligibilityEngine.cs
│   └── LoanEventPipeline.cs
└── Models/
    ├── Config.cs                      NOTE: namespace is `LoanEventProcessor`, not `.Models` (see §16)
    ├── LoanEligibilityRequest.cs       namespace `LoanEventProcessor.Models`
    ├── LoanEligibilityResponseEvent.cs namespace `LoanEventProcessor.Models`
    └── ProcessingResult.cs             namespace `LoanEventProcessor.Models`
```

Folder = feature/responsibility grouping (`Authentication`, `Subscriber`,
`Publisher`, `Persistence`, `Processing`, `Models`), not layered
(`Controllers`/`Services`/`Repositories`). Follow this grouping for new code:
a new capability gets its own folder named after its noun (e.g. a future
`DeadLetter/` folder), not a generic `Services/` dumping ground.

---

## 4. Dependency Injection

DI is deliberately minimal and manual — a **plain `ServiceCollection`**, not
the generic host's builder:

```csharp
var services = new ServiceCollection();
services.AddSingleton(typeof(ILogger<>), typeof(SimpleConsoleLogger<>));
services.AddSingleton(config);
services.AddSingleton(replayStore);
services.AddSingleton<HttpClient>();
services.AddSingleton<PublishClient>();
services.AddSingleton<LoanEventMapper>();
services.AddSingleton<LoanEventValidator>();
services.AddSingleton<EligibilityEngine>();
services.AddSingleton<LoanEventPipeline>();

var provider = services.BuildServiceProvider();
```

Rules that follow from the existing code:

- **Everything is `AddSingleton`.** There is no scoped/transient lifetime
  anywhere — the process handles one event at a time in a single loop, so
  per-request scoping has no meaning here. New services should be
  singletons too unless there's a concrete reason otherwise.
- **Not everything goes through the container.** `ISalesforceAuthClient`
  (`JwtBearerAuthClient`) is `new`'d directly in `Program.cs` and is
  **never registered** in the `ServiceCollection`. This is because it needs
  a dedicated `HttpClient` instance rather than the shared singleton one.
- **Runtime-valued objects use `ActivatorUtilities.CreateInstance`.**
  `CometDClient` needs constructor arguments only known after login
  (`instanceUrl`, `accessToken`) plus DI-resolved ones (`ILogger<CometDClient>`).
  Rather than registering a factory delegate, the code calls:
  ```csharp
  ActivatorUtilities.CreateInstance<CometDClient>(
      provider, cometdHttpClient, session.InstanceUrl, session.AccessToken, config.ApiVersion);
  ```
  This is the established pattern for **any class that mixes DI singletons
  with values only known at runtime** — follow it for future subscriber
  implementations rather than introducing a factory interface or changing
  `CometDClient`'s constructor shape to accept only DI types.
- **`Config` and `ReplayStore` are constructed before the container exists**
  (`Config.FromEnvironment()`, `new ReplayStore(...)`) and then registered
  as already-built instances (`services.AddSingleton(config)`), not via
  `AddSingleton<Config>()` type registration. Follow this for any other
  "read once at startup" singleton.

---

## 5. Configuration

All configuration is environment-variable driven through a single static
factory, `Config.FromEnvironment()` (`Models/Config.cs`). There is **no
`IConfiguration`/`appsettings.json` binding** for Salesforce or business
settings — `appsettings.json` only carries the `Logging` section, and even
that section is inert because logging goes through the hand-rolled
`SimpleConsoleLogger<T>`, not Microsoft.Extensions.Logging's console
provider.

`Config` is a plain `internal sealed class` with `required`/init-only
properties, populated by three small local helper functions defined inside
`FromEnvironment()`:

```csharp
static string Req(string name)              // throws if missing/blank
static string Opt(string name, string fallback)   // falls back to a default
static string? OptNullable(string name)     // returns null if unset
static IReadOnlySet<string> RequiredPicklistValues(string name)  // CSV -> HashSet, required
static IReadOnlySet<string> PicklistValues(string name, string fallback)  // CSV -> HashSet, optional
```

Follow this pattern for new config values — add a property to `Config`, then
read it with `Req`/`Opt`/`OptNullable` inside `FromEnvironment()`. Do not
introduce `IOptions<T>`, `IConfiguration`, or `appsettings.json` binding for
new settings; it would be inconsistent with every existing setting.

Cross-field validation (e.g. "JWT mode requires a private key path") is done
with plain `if` + `throw new InvalidOperationException(...)` **after** the
object is constructed, at the end of `FromEnvironment()` — not via data
annotations or a separate validator class.

**Addition — Salesforce field-name config.** `Config` also exposes
`IncomingField*` (10 properties, read by `LoanEventMapper`) and
`OutgoingField*` (7 properties, read by `PublishClient`) — the `__c` API
field names on the inbound request payload and the outbound
`LoanEligibilityResponse__e` object, each populated via `Opt(name,
fallback)` the same way as every other setting. These were added after the
first real deployment: the exact field API names are **org-specific and
could not be verified until running against a real org** — the initial
build hardcoded plausible-looking names (`Applicant_Name__c`, `Reason__c`,
…) that turned out to be wrong (`INVALID_FIELD` errors from Salesforce).
Rather than hardcoding a corrected guess and requiring a rebuild every time
a field name doesn't match an org's schema, these became environment
variables like everything else. See §11 for how `PublishClient`/
`LoanEventMapper` consume them and §18 for the full variable list.

`.env` is loaded once, at the very top of `Program.cs`, via `DotNetEnv`:

```csharp
Env.Load();               // no-op if .env is missing
var config = Config.FromEnvironment();
```

---

## 6. Authentication

`Authentication/ISalesforceAuthClient.cs` defines a one-method interface:

```csharp
internal interface ISalesforceAuthClient
{
    Task<SalesforceSession> LoginAsync(CancellationToken ct);
}
```

`JwtBearerAuthClient` is the only implementation, doing the OAuth2 JWT
Bearer flow by hand:

1. Build header/claims JSON, base64url-encode.
2. Sign with `RSA` loaded from a `.pfx` certificate
   (`X509Certificate2` + `GetRSAPrivateKey()`), using
   `X509KeyStorageFlags.Exportable | EphemeralKeySet`.
3. POST the signed assertion (`grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer`)
   to `{LoginUrl}/services/oauth2/token`.
4. Parse `access_token` + `instance_url` from the JSON response into a
   `SalesforceSession` record.

`SalesforceSession` (`internal sealed record SalesforceSession(string AccessToken, string InstanceUrl)`)
is declared **in the same file** as its producer, `JwtBearerAuthClient.cs` —
this "small companion type lives next to its producer" pattern repeats
elsewhere (see `ValidationResult` in §9). Follow it rather than giving every
type its own file.

`Config.AuthMode` exists (`"jwt"` by default) but there is currently only one
auth implementation — no username/password or OAuth "web server" flow is
wired up despite the README mentioning that as a starting point historically.
Do not assume a second `ISalesforceAuthClient` implementation exists; if you
add one, gate it on `Config.AuthMode` in `Program.cs` the same way the
(now-removed) transport switch would have gated `IEventSubscriber`
implementations — see §7.

The session's `AccessToken`/`InstanceUrl` are captured once at startup and
passed by value into `CometDClient` and into every `PublishClient.PublishResultAsync`
call. There is no automatic re-login on 401; `CometDClient` only has
`UpdateAccessToken(string)` to swap a token after **manual** re-auth — nothing
in `Program.cs` currently calls it. Long-running sessions rely on the JWT
flow's token being valid for the life of the process.

---

## 7. Event Subscription

`Subscriber/IEventSubscriber.cs` is the abstraction for "a thing that
subscribes to Salesforce events and delivers messages as `JsonObject`":

```csharp
internal interface IEventSubscriber
{
    Task InitializeAsync(CancellationToken ct);
    Task SubscribeAsync(string channel, long replayId, CancellationToken ct);
    Task ConnectLoopAsync(string channel, Func<long> getReplayId, Func<JsonObject, Task> onEvent, CancellationToken ct);
    void UpdateAccessToken(string accessToken);
}
```

**`CometDClient` is the only implementation today.** The interface exists so
a second subscription transport can be added later (for example, a
gRPC-based Salesforce Pub/Sub API client) without reshaping
`LoanEventPipeline` or `Program.cs`'s event-processing closure — a gRPC-based
implementation was previously scaffolded against this interface and later
removed at the user's request, but the interface itself was kept
specifically as that seam. **If you add a second transport:**
- Implement `IEventSubscriber` fully.
- Normalize whatever wire format the transport uses into the **same
  `JsonObject` shape** `CometDClient` produces (a Bayeux-style message with
  `channel`, `data.event.replayId`, `data.payload`) so `LoanEventMapper`
  does not need transport-specific branches. If the wire format cannot be
  shoehorned into that shape, that is a signal `LoanEventMapper`/the
  `onEvent` contract need to change too — don't silently diverge.
- Select the transport in `Program.cs` via a `Config`-driven switch (a
  `SF_EVENT_TRANSPORT`-style env var was the previous approach) rather than
  compile-time conditionals.

`CometDClient` (`internal sealed class CometDClient : IEventSubscriber`) is a
**from-scratch Bayeux protocol client** — no CometD/Salesforce NuGet
package is used. It talks directly to `{instanceUrl}/cometd/{apiVersion}`
using `HttpClient` + `System.Text.Json.Nodes` (`JsonObject`/`JsonArray`),
implementing:

- `HandshakeAsync` — POST `/meta/handshake`, capture `clientId`.
- `SubscribeAsync(channel, replayId, ct)` — POST `/meta/subscribe` with the
  replay extension: `ext.replay[channel] = replayId`.
- `ConnectLoopAsync(channel, getReplayId, onEvent, ct)` — long-polls
  `/meta/connect` in a `while (!ct.IsCancellationRequested)` loop, invoking
  `onEvent(msg)` for every message whose `channel` matches and has a `data`
  object.

This is a **zero-third-party-dependency choice**, stated explicitly in the
project's own README: "fewer unknowns to trust, and nothing to go stale or
get abandoned upstream." Don't introduce a CometD/EMP-connector NuGet
package to replace this without being asked — it's an intentional trade-off,
not an oversight.

### Reconnect behavior (do not simplify)

`ConnectLoopAsync` has three distinct failure branches, each with different
recovery semantics — this nuance matters and should be preserved:

| Failure | Handling |
|---|---|
| `OperationCanceledException` while `ct.IsCancellationRequested` | break out of the loop — clean shutdown |
| `OperationCanceledException` NOT from our token (e.g. HttpClient timeout) | log + `Delay(5s)` + `continue` (retry `/meta/connect`, same session) |
| `HttpRequestException` (transport failure) | `Delay(5s)` → re-`HandshakeAsync` → re-`SubscribeAsync` → `continue` |
| any other `Exception` | log + `Delay(5s)` + `continue` |
| `/meta/connect` response with `successful != true` | re-`HandshakeAsync` → re-`SubscribeAsync` using `getReplayId()` (not a cached value) — ensures resubscription always starts from the last **committed** checkpoint |

`getReplayId` is passed as a `Func<long>` (not a captured `long` value)
specifically so every resubscribe call reads the current value from
`ReplayStore`, which may have advanced since the loop started.

---

## 8. Event Models

`Models/` holds plain data-carrier classes, one concept per file:

- `LoanEligibilityRequest` — the inbound domain event. Nullable properties
  throughout (`string?`, `decimal?`, `int?`) because it's built from
  untyped, unvalidated JSON before validation runs. Carries CometD metadata
  (`ReplayId`, `CreatedDate`, `CreatedById`) alongside business fields.
- `ProcessingResult` — the internal outcome of running the pipeline
  (`Eligibility`, `Reason`, `DebtToIncomePercentage`, `RiskCategory`,
  `RecommendedLoanAmount`). Init-only properties, no nullability except
  `RecommendedLoanAmount` (explicitly documented as "null when the
  applicant is rejected").
- `LoanEligibilityResponseEvent` — the shape published back to Salesforce.
  Distinct from `ProcessingResult` even though the fields largely mirror it
  — this is intentional layering: `ProcessingResult` is the pipeline's
  internal vocabulary (`DebtToIncomePercentage`), `LoanEligibilityResponseEvent`
  is the outbound wire vocabulary (`DebtToIncomeRatio`), and `PublishClient`
  is the only place that maps one to the other and to the actual
  `__c`-suffixed Salesforce field names — those names are resolved from
  `Config.OutgoingField*` rather than hardcoded (see §5, §11). Do not
  collapse these two types — the seam is what lets the internal model's
  naming diverge from Salesforce's without touching business logic.

All model classes use `internal sealed class` with either `{ get; set; }`
(mutable, for `LoanEligibilityRequest`, which is built field-by-field by the
mapper) or `{ get; init; }` (immutable, for results/events, which are built
once via object initializer). Follow this split: **inputs being assembled
are mutable, outputs being constructed are init-only.**

---

## 9. Validation

`Processing/LoanEventValidator.cs` — a single class, single method
(`Validate(LoanEligibilityRequest) -> ValidationResult`), no `IValidator<T>`
abstraction, no FluentValidation or DataAnnotations. Validation is a
**flat sequence of early-return guard clauses**:

```csharp
if (string.IsNullOrWhiteSpace(loanEvent.ApplicantName))
    return ValidationResult.Invalid("Applicant Name is required.");
if (loanEvent.MonthlyIncome is not > 0)
    return ValidationResult.Invalid("Monthly Income is required and must be greater than 0.");
// ... more guards ...
return ValidationResult.Valid();
```

`ValidationResult` is a companion `internal sealed record` declared **at the
bottom of the same file** (same pattern as `SalesforceSession` — see §6),
with two static factories (`Valid()` / `Invalid(string)`) instead of a public
constructor call at each use site.

Only the **first** failing rule is returned (no aggregation of multiple
errors) — validation stops at the first problem. New validation rules should
be appended to this same guard-clause chain in `Validate`, in the same style,
not refactored into a rules list/pipeline unless asked.

`LoanEventValidator` takes `Config` in its constructor and reads
`EmploymentStatusValues`/`LoanTenureValues` (org-specific picklist values) —
these are the only two rules that are configuration-driven rather than
hardcoded; every numeric threshold (income > 0, loan amount > 10,000, credit
score 300–900) is a literal in the guard clause itself, not a `Config`
property. This split is intentional: picklist values are genuinely
org-specific data, while the numeric bounds are structural business
invariants that happen to live inline in code — don't move numeric bounds
into `Config` casually; that would be a bigger design change than it looks.

---

## 10. Business Processing

`Processing/EligibilityEngine.cs` is the rules engine, and it is the most
business-sensitive file in the repository. It is pure and deterministic:
`Evaluate(LoanEligibilityRequest) -> ProcessingResult`, no I/O beyond
logging. Constants at the top of the class name every threshold:

```csharp
private const decimal LowDebtToIncomeThreshold = 35m;
private const decimal MediumDebtToIncomeThreshold = 50m;
private const int ConditionalApprovalCreditScore = 650;
private const int ApprovalCreditScore = 750;
private const decimal RecommendedLoanIncomeMultiplier = 24m;
private const decimal MaximumRecommendedLoanAmount = 500_000m;
```

Decisioning is expressed as **C# tuple pattern `switch` expressions** over
`(dti, creditScore)`, not nested `if`/`else`:

```csharp
private static string GetRiskCategory(decimal dti, int creditScore) =>
    (dti, creditScore) switch
    {
        (< LowDebtToIncomeThreshold, >= ApprovalCreditScore) => "Low",
        (< LowDebtToIncomeThreshold, >= ConditionalApprovalCreditScore) => "Medium",
        (< LowDebtToIncomeThreshold, _) => "High",
        (< MediumDebtToIncomeThreshold, >= ConditionalApprovalCreditScore) => "Medium",
        (< MediumDebtToIncomeThreshold, _) => "High",
        _ => "High"
    };
```

### Decision matrix (as implemented — do not "correct" without a business sign-off)

```mermaid
flowchart TD
    Start["DTI = ExistingEMI / MonthlyIncome * 100"] --> A{"DTI < 35%?"}
    A -- yes --> B{"Score >= 750?"}
    B -- yes --> Approved["Approved"]
    B -- no --> C{"Score >= 650?"}
    C -- yes --> CondA["Conditionally Approved"]
    C -- no --> RejA["Rejected: Credit Score below 650"]
    A -- no --> D{"DTI < 50%?"}
    D -- yes --> E{"Score >= 750?"}
    E -- yes --> RejQ3["Rejected: 'Rejected under Q3: DTI 35-50%' (even with high score)"]
    E -- no --> F{"Score >= 650?"}
    F -- yes --> CondB["Conditionally Approved"]
    F -- no --> RejB["Rejected: Credit Score below 650"]
    D -- no --> RejC["Rejected: DTI >= 50%"]
```

Note the counter-intuitive branch: a DTI of 35–50% with a credit score
**≥750** is **Rejected** ("Rejected under Q3: debt-to-income is between 35%
and 50%"), not approved — a high credit score does not override a mid-range
DTI in this policy. This is encoded exactly as the business specified it
("Q3" appears to reference a specific requirement/question from the original
spec) — treat this as intentional policy, not a bug, unless a domain owner
says otherwise.

After the eligibility/risk lookup, `Evaluate` applies one more rule: for any
non-Rejected outcome, `recommendedLoanAmount = min(MonthlyIncome * 24, 500,000)`;
if the applicant's `RequestedLoanAmount` exceeds that **and** the outcome was
`"Approved"` (not already `"Conditionally Approved"`), the outcome is
downgraded to `"Conditionally Approved"` with a new `Reason` that overwrites
the earlier one. This two-stage evaluation (lookup, then amount-based
downgrade) is deliberate — keep it as two steps rather than folding the
amount check into the `switch` expression.

`LoanEventPipeline` (`Processing/LoanEventPipeline.cs`) is the orchestrator:
`Map` → log the mapped event as indented JSON → `Validate` (short-circuit to
a `"Assessment Failed"` `ProcessingResult` if invalid) → `Evaluate`. It
returns a tuple `(LoanEligibilityRequest LoanEvent, ProcessingResult Result)`
rather than a dedicated wrapper type — follow this "return a named tuple"
convention for small multi-value returns in this codebase rather than
introducing a new record type for every such case.

---

## 11. Publishing

`Publisher/PublishClient.cs` is a single class, single public method
(`PublishResultAsync`), doing a synchronous-style REST call:

1. Map `(LoanEligibilityRequest, ProcessingResult)` into a
   `LoanEligibilityResponseEvent`, then into a **`Dictionary<string,
   object?>`** keyed by the `__c` field names resolved from
   `Config.OutgoingField*` (`OutgoingFieldApplicationId`,
   `OutgoingFieldAssessmentDate`, …, each defaulting to the same literal
   that used to be hardcoded, e.g. `ApplicationId__c`) — this dictionary,
   not `LoanEligibilityResponseEvent` itself, is what gets serialized and
   sent. `LoanEligibilityResponseEvent` exists as an intermediate, readable
   domain shape; the Salesforce field-name mapping only happens at the last
   moment before serialization.
   **Originally this was a hardcoded anonymous object** (matching §19's
   "hand-written, no reflection-based mapping" rule literally). It became a
   config-keyed dictionary because the guessed field API names didn't match
   the real org schema (`Reason__c` was rejected with `INVALID_FIELD` on
   first deploy) — see §5. The mapping is still hand-written field-by-field;
   only the literal string for each key moved from code into `Config`, so
   §19's "no reflection/AutoMapper" rule still holds in spirit.
2. `POST {instanceUrl}/services/data/v{ApiVersion}/sobjects/{OutgoingEventObject}/`
   with a Bearer token, using `System.Text.Json.JsonSerializer.Serialize`
   directly on the dictionary (no custom converters, no `JsonPropertyName`
   attributes — the dictionary's keys are the exact JSON keys sent).
3. Retry loop: **3 attempts, linear backoff** (`Task.Delay(TimeSpan.FromSeconds(attempt))`
   — 1s, 2s, then a 3rd attempt with no further delay since it either
   succeeds or throws). On success, logs and returns. On exhausting all
   attempts, throws `InvalidOperationException` with the last response body.

`instanceUrl`/`accessToken` are passed as **parameters** to
`PublishResultAsync` rather than injected via `Config`/DI — because they are
runtime session values (from `SalesforceSession`), consistent with how
`CometDClient` receives them. `PublishClient` itself only takes
`HttpClient`/`Config`/`ILogger` via DI constructor injection.

`LoanEventMapper` (`Processing/LoanEventMapper.cs`) applies the identical
pattern in the opposite direction: it now takes `Config` via DI and reads
each inbound payload field by `Config.IncomingField*` instead of a hardcoded
literal, for the same reason (the guessed `Applicant_Name__c` also didn't
match the real org schema).

---

## 12. Error Handling

There is no global exception handler / middleware — error handling is
local, close to the operation that can fail:

- **Per-event isolation**: the `onEvent` callback in `Program.cs` wraps the
  entire `Map → Validate → Evaluate → Publish → Set(replayId)` chain in a
  single `try/catch (Exception ex)`, logging and **swallowing** the
  exception so one bad event does not crash the whole subscription loop or
  block subsequent messages. Because `replayStore.Set` is the last line
  inside the `try`, a failure anywhere upstream (including publish
  failures) means the replay checkpoint is **not** advanced — Salesforce
  will redeliver that event after a restart. This is the de facto
  at-least-once/retry mechanism; there is no separate dead-letter queue.
- **Transport-level errors** (`CometDClient.ConnectLoopAsync`) are caught
  and retried in-place (see §7's reconnect table) rather than bubbling up
  to crash the process.
- **Fail-fast at startup**: `Config.FromEnvironment()` throws
  `InvalidOperationException` immediately for missing required env vars or
  invalid cross-field combinations — startup failures are not caught
  anywhere and are expected to crash the process (container orchestrator
  restarts it).
- **Library methods throw, callers decide.** `PublishClient.PublishResultAsync`
  throws after exhausting retries; it does not swallow. It's the caller
  (`Program.cs`'s `onEvent`) that decides to catch-and-log. Keep this
  separation: low-level clients (`CometDClient`, `PublishClient`,
  `JwtBearerAuthClient`) throw on unrecoverable failure; only the top-level
  orchestration in `Program.cs` decides whether to swallow and continue.

---

## 13. Retry Strategy

Two independent, hand-rolled retry mechanisms exist — there is no Polly or
similar resilience library:

| Component | Trigger | Strategy |
|---|---|---|
| `PublishClient.PublishResultAsync` | non-success HTTP response | Fixed 3 attempts, **linear** backoff (`attempt` seconds: 1s, 2s), throws after attempt 3 |
| `CometDClient.ConnectLoopAsync` | transport/handshake/connect failure | Unbounded retries, **fixed 5s delay**, loops forever until cancellation (no max-attempt ceiling — a long-lived subscription is expected to keep trying indefinitely) |

Note the deliberate asymmetry: publishing a single event is bounded (fail
loudly after 3 tries so the event isn't silently dropped — see §12's
replay-checkpoint behavior), while the subscription connection itself is
unbounded (a transient network blip should never permanently kill the
worker). Preserve this asymmetry when adding new retry logic — bound
retries for a single unit of work, don't bound retries for maintaining the
long-lived subscription itself.

---

## 14. Logging Standards

Logging goes through standard `Microsoft.Extensions.Logging.ILogger<T>`
**interfaces**, but the **implementation** is a hand-rolled
`SimpleConsoleLogger<T>` (`SimpleConsoleLogger.cs`) registered as the open
generic for `ILogger<>` — not the standard `Microsoft.Extensions.Logging.Console`
provider:

```csharp
services.AddSingleton(typeof(ILogger<>), typeof(SimpleConsoleLogger<>));
```

`SimpleConsoleLogger<T>` writes `"{HH:mm:ss} [{LogLevel}] {typeof(T).Name}: {message}"`
to `Console.WriteLine`, with the exception (if any) printed on the next
line via `Console.WriteLine(exception)`. `IsEnabled` always returns `true`
(no level filtering — `appsettings.json`'s `Logging.LogLevel` section is
effectively **not honored** by this logger). `BeginScope` returns a no-op
`NullScope`.

`SimpleConsoleLogger<T>` is the **one `public` class** in the codebase —
everything else is `internal`. This is presumably because it's a generic
type resolved by the DI container's reflection-based `AddSingleton(typeof(..),
typeof(..))` registration, though `internal` types are resolvable by DI
within the same assembly too; treat this as an established fact of the
codebase rather than a pattern to replicate elsewhere without reason.

Message conventions to follow for new logging:
- Structured logging with named placeholders, e.g.
  `_logger.LogInformation("[eligibility] ApplicationId={ApplicationId}, ...", loanEvent.ApplicationId, ...)`
  — never string-interpolate values directly into the message template.
- A **bracketed lowercase tag prefix** identifying the subsystem:
  `[stream]` (CometDClient), `[auth]` (via `Console.WriteLine`, an
  exception to the rule — see below), `[eligibility]` (EligibilityEngine),
  `[validation]` (LoanEventPipeline), `[publish]` (PublishClient), `[error]`
  (Program.cs's catch block), `[init]`. Use the same convention
  (`[newsubsystem]`) for any new component's log lines.
- `JwtBearerAuthClient.LoginAsync` uses a bare `Console.WriteLine($"[auth] Connected to {instanceUrl} as {_config.Username}")`
  instead of `ILogger` — this is an inconsistency in the existing code
  (`JwtBearerAuthClient` isn't constructed via DI, so it has no `ILogger`
  injected); be aware of it, but match `ILogger` + structured logging for
  any new component that does go through DI.

---

## 15. Replay Handling

`Persistence/ReplayStore.cs` is a minimal file-based checkpoint:

```csharp
public long Get()   // reads {"replayId": N} from disk; -1 if missing/unparseable
public void Set(long replayId)  // overwrites the file with {"replayId": N}
```

- `-1` = Salesforce Streaming API convention for "subscribe to new events
  only from now on." `-2` (all retained events, subject to the org's
  retention window) is documented in a comment as the alternative for a
  first-run backfill, but is **not currently wired to any config/env
  var** — switching to `-2` today means manually editing the constant.
- The path comes from `Config.ReplayStorePath` (env var `REPLAY_STORE_PATH`,
  default `.replay-id.json`), resolved to an absolute path in `Program.cs`
  via `Path.GetFullPath(...)` before constructing `ReplayStore`.
- `ReplayStore` has **no locking/atomicity** around the file write — fine
  for the current single-threaded, single-event-at-a-time processing
  model. Do not add concurrent event processing without revisiting this.
- The checkpoint is advanced **only after a successful publish** (see
  §12) — `replayStore.Set(loanEvent.ReplayId)` is the last statement in the
  `onEvent` callback's `try` block, using the replay ID captured **on the
  event itself** (`LoanEligibilityRequest.ReplayId`, set by `LoanEventMapper`
  from `data.event.replayId`), not a separately tracked "current" value.
- The README explicitly flags this file as **not production-durable**
  ("local container disk does not survive a restart") and suggests Azure
  Table Storage as a future swap, keeping the same `Get()`/`Set(long)`
  shape so `Program.cs` wouldn't need to change. No such swap exists yet —
  do not assume a durable store is present.

---

## 16. Azure Deployment

Documented in `EventProcessor/README.md` (not implemented as IaC/Bicep/Terraform
in this repo — deployment is a set of `az` CLI instructions):

- Target: **Azure Container Apps**, `--min-replicas 1 --max-replicas 1`,
  `--ingress disabled`. This is load-bearing, not incidental: a CometD
  subscription is a single stateful long-poll connection — running more
  than one replica would create duplicate, competing subscriptions to the
  same channel. Never suggest autoscaling this service without flagging
  that trade-off.
- Secrets (`SF_CLIENT_SECRET`, JWT password) are passed via Container Apps
  `--secrets` + `secretref:` env var indirection, not plain `--env-vars`.
- The README's own "Production hardening" section (JWT-only auth via Key
  Vault + managed identity, durable replay store, dead-letter path,
  Application Insights, subscription-health alerting) describes **future
  work, not current state** — do not assume any of it is implemented.

---

## 17. Docker

Standard multi-stage Dockerfile, generated by the .NET Worker SDK template
pattern (`base` → `build` → `publish` → `final`):

- `base`/`final`: `mcr.microsoft.com/dotnet/runtime:10.0`, runs as
  `$APP_UID` (non-root).
- `build`: `mcr.microsoft.com/dotnet/sdk:10.0`, `dotnet restore` then
  `dotnet build`.
- `publish`: `dotnet publish ... /p:UseAppHost=false`.
- Entry point: `ENTRYPOINT ["dotnet", "EventProcessor.dll"]`.

Note: the Dockerfile's `COPY`/`WORKDIR` lines reference
`EventProcessor/EventProcessor.csproj` and `EventProcessor.csproj`, while the
actual project file is named `LoanEventProcessor.csproj` — this is a
pre-existing mismatch in the repository, not something introduced by recent
changes. Be aware the Dockerfile may need the correct filename to build
successfully; don't "fix" it silently as a side effect of an unrelated
change — call it out if you touch the Dockerfile.

`DockerDefaultTargetOS` is set to `Linux` in the `.csproj`.

---

## 18. Configuration via Environment Variables

Complete list of environment variables read by `Config.FromEnvironment()`
(`Models/Config.cs`), all loaded via `.env` (DotNetEnv) or the real process
environment:

| Variable | Required? | Default | Notes |
|---|---|---|---|
| `SF_LOGIN_URL` | no | `https://login.salesforce.com` | |
| `SF_USERNAME` | **yes** | — | |
| `SF_CLIENT_ID` | **yes** | — | Connected App consumer key |
| `SF_CLIENT_SECRET` | no | `null` | present for OAuth flows not currently implemented |
| `SF_AUTH_MODE` | no | `"jwt"` | only `"jwt"` is actually implemented |
| `SF_JWT_PRIVATE_KEY_PATH` | conditionally required | — | required when `SF_AUTH_MODE=jwt` |
| `SF_JWT_PRIVATE_KEY_PASSWORD` | no | `null` | `.pfx` password |
| `INCOMING_EVENT_CHANNEL` | no | `/event/Loan_Management__e` | CometD channel |
| `INCOMING_FIELD_APPLICATION_ID` | no | `ApplicationId__c` | inbound payload field read by `LoanEventMapper` |
| `INCOMING_FIELD_APPLICANT_NAME` | no | `Applicant_Name__c` | corrected post-deploy — see §5 |
| `INCOMING_FIELD_MONTHLY_INCOME` | no | `Monthly_Income__c` | |
| `INCOMING_FIELD_EXISTING_EMI` | no | `Existing_EMI__c` | |
| `INCOMING_FIELD_CREDIT_SCORE` | no | `Credit_Score__c` | |
| `INCOMING_FIELD_EMPLOYMENT_STATUS` | no | `Employment_Status__c` | |
| `INCOMING_FIELD_LOAN_TENURE` | no | `Loan_Tenure__c` | |
| `INCOMING_FIELD_REQUESTED_LOAN_AMOUNT` | no | `Requested_Loan_Amount__c` | |
| `INCOMING_FIELD_CREATED_DATE` | no | `CreatedDate` | |
| `INCOMING_FIELD_CREATED_BY_ID` | no | `CreatedById` | |
| `OUTGOING_EVENT_OBJECT` | no | `LoanEligibilityResponse__e` | sObject API name for publish |
| `OUTGOING_FIELD_APPLICATION_ID` | no | `ApplicationId__c` | outbound field written by `PublishClient` |
| `OUTGOING_FIELD_ASSESSMENT_DATE` | no | `Assessment_Date__c` | |
| `OUTGOING_FIELD_ELIGIBILITY_STATUS` | no | `Eligibility_Status__c` | |
| `OUTGOING_FIELD_REASON` | no | `Reason__c` | corrected post-deploy — see §5 |
| `OUTGOING_FIELD_DEBT_TO_INCOME_RATIO` | no | `Debt_to_Income_Ratio__c` | |
| `OUTGOING_FIELD_RISK_CATEGORY` | no | `Risk_Category__c` | |
| `OUTGOING_FIELD_RECOMMENDED_LOAN_AMOUNT` | no | `Recommended_Loan_Amount__c` | |
| `VALID_EMPLOYMENT_STATUSES` | **yes** | — | comma-separated, case-insensitive set |
| `VALID_LOAN_TENURES` | no | `12,24,36,48,60` | comma-separated, case-insensitive set |
| `REPLAY_STORE_PATH` | no | `.replay-id.json` | resolved to an absolute path at startup |

**The `INCOMING_FIELD_*`/`OUTGOING_FIELD_*` defaults above are best-guess
field API names, not verified Salesforce metadata.** They exist precisely
because they couldn't be confirmed without a real org (§5) — two of them
(`Applicant_Name__c`, `Reason__c`) were already found to be wrong and
overridden. Don't treat the remaining defaults as correct; verify each
against the org's Object Manager before relying on them silently working.

`ApiVersion` (`"60.0"` default) is a `Config` property but has **no
corresponding environment variable** — it can only be changed by editing the
default in code. If a new env var is needed, follow the existing
`Req`/`Opt`/`OptNullable` helper pattern (§5) rather than reading
`Environment.GetEnvironmentVariable` inline elsewhere.

---

## 19. Coding Standards

- **Nullable reference types enabled** (`<Nullable>enable</Nullable>`) —
  and the codebase actually uses `?` meaningfully (e.g. every field on
  `LoanEligibilityRequest` before validation) rather than suppressing
  warnings. New nullable-input models should follow the same honesty:
  don't mark a field non-nullable just to avoid `?`.
- **`ImplicitUsings` enabled** — no `using System;` boilerplate; only
  non-default namespaces are imported explicitly.
- **`internal` by default.** Only `SimpleConsoleLogger<T>` is `public`
  (see §14). New classes should be `internal sealed class` unless there's
  a specific reason for another accessibility/inheritance shape.
- **`sealed` by default.** Every concrete class in the codebase is
  `sealed`. No class is currently designed for inheritance.
- **Records for small immutable value types** (`SalesforceSession`,
  `ValidationResult`), classes with `init` properties for larger DTOs
  (`ProcessingResult`, `LoanEligibilityResponseEvent`), classes with
  settable properties only for objects built incrementally
  (`LoanEligibilityRequest`, `Config` is the exception — `Config` uses
  `init` despite being built via named-parameter object initializer, since
  it's constructed once, atomically, in `FromEnvironment()`).
- **Switch expressions with tuple patterns** for multi-input decision
  logic (`EligibilityEngine`), not chained `if`/`else if`.
- **Guard-clause early returns** for validation (`LoanEventValidator`), not
  a single boolean built up across conditions.
- **No XML doc comments on most members** — only a sparse `///` summary on
  a class or a non-obvious method here and there (e.g. `CometDClient`'s
  class summary, `UpdateAccessToken`'s "call after re-authenticating"
  note). Comments explain **why**, not what — follow that ratio; don't
  blanket-comment every method.
- **No dependency injection attributes, no `[Required]` data annotations,
  no source generators, no reflection-based mapping (AutoMapper etc.)** —
  every mapping (`LoanEventMapper`, `PublishClient`'s payload construction)
  is hand-written property-by-property. Keep new mappings hand-written too.
  **Exception, added deliberately (see §5, §11):** the Salesforce `__c`
  field *names* used in that hand-written mapping are no longer literals —
  they're resolved from `Config.IncomingField*`/`Config.OutgoingField*`.
  This is a config-value substitution, not reflection-based mapping: which
  C# property goes to which JSON key is still fully explicit in code; only
  the literal string for each key moved to `Config`.

---

## 20. Naming Conventions

- **Classes**: `Noun` + role suffix — `...Client` (I/O boundary:
  `CometDClient`, `PublishClient`, `JwtBearerAuthClient`), `...Engine`
  (business rules: `EligibilityEngine`), `...Pipeline` (orchestrator:
  `LoanEventPipeline`), `...Mapper`/`...Validator` (single-responsibility
  transform: `LoanEventMapper`, `LoanEventValidator`), `...Store`
  (persistence: `ReplayStore`), `...Result`/`...Event`/`...Request` (data
  carriers).
- **Interfaces**: `I` prefix, named for capability —
  `ISalesforceAuthClient`, `IEventSubscriber`.
- **Private fields**: `_camelCase`.
- **Constants**: `PascalCase` (`LowDebtToIncomeThreshold`), not
  `SCREAMING_CASE`.
- **Env vars**: `SF_` prefix for anything Salesforce-connection-specific
  (`SF_LOGIN_URL`, `SF_CLIENT_ID`, `SF_AUTH_MODE`, `SF_JWT_*`), otherwise a
  plain descriptive `SCREAMING_SNAKE_CASE` name tied to the business domain
  (`INCOMING_EVENT_CHANNEL`, `VALID_EMPLOYMENT_STATUSES`,
  `REPLAY_STORE_PATH`). Follow the `SF_` prefix convention for any new
  Salesforce-connection setting.
- **Log tag prefixes**: lowercase, bracketed, one word —
  `[stream]`, `[auth]`, `[eligibility]`, `[validation]`, `[publish]`,
  `[init]`, `[error]` (see §14).
- **Salesforce field names**: at the serialization boundary
  (`LoanEventMapper`'s reads, `PublishClient`'s payload dictionary), the
  field name string itself is never renamed/abbreviated to match C#
  conventions — but as of the org-schema fix in §5, that string is read
  from `Config.IncomingField*`/`Config.OutgoingField*` rather than being a
  literal inline in the mapping code. The `Config` **property** names
  (`IncomingFieldApplicantName`, `OutgoingFieldReason`, …) do follow C#
  PascalCase; only the **value** they hold is the literal Salesforce API
  name.
- **Env vars for field names**: `INCOMING_FIELD_*` / `OUTGOING_FIELD_*`
  prefix, one var per mapped field, matching the `Config` property name in
  `SCREAMING_SNAKE_CASE` (`OutgoingFieldReason` → `OUTGOING_FIELD_REASON`).

---

## 21. Class Responsibilities

| Class | Responsibility | Does NOT do |
|---|---|---|
| `Program.cs` | Composition root: load config, build DI container, auth, wire up subscriber → pipeline → publisher → replay checkpoint, own the `CancellationTokenSource` | Business logic, validation, mapping |
| `Config` | Parse and validate environment variables into a typed object | Any I/O beyond `Environment.GetEnvironmentVariable` |
| `JwtBearerAuthClient` | Build+sign a JWT assertion, exchange it for a Salesforce session | Retrying, token refresh, caching |
| `CometDClient` | Bayeux handshake/subscribe/long-poll, reconnect-on-failure, deliver raw messages | Interpreting message contents, business logic |
| `IEventSubscriber` | Define the transport-agnostic subscription contract | Have more than one implementation today |
| `LoanEventMapper` | Convert a raw `JsonObject` message into a typed `LoanEligibilityRequest`, using field names resolved from `Config.IncomingField*` | Validate values, apply business rules |
| `LoanEventValidator` | Reject structurally/business-invalid requests before evaluation | Mutate/normalize the request |
| `EligibilityEngine` | Pure business-rule evaluation → `ProcessingResult` | I/O, mapping, validation |
| `LoanEventPipeline` | Orchestrate Map → Validate → Evaluate, short-circuiting on invalid input | Publish, checkpoint |
| `PublishClient` | Translate a result into Salesforce's payload shape using field names resolved from `Config.OutgoingField*`, POST with retry | Decide *whether* to publish (caller's job) |
| `ReplayStore` | Persist/read the last successfully processed replay ID | Any awareness of *why* an ID advanced |
| `SimpleConsoleLogger<T>` | Minimal console `ILogger<T>` implementation | Level filtering, structured sinks, scopes |

---

## 22. Separation of Concerns

The dominant seam is **transport vs. domain vs. wire-format**:

- **Transport** (`CometDClient`, `PublishClient`'s HTTP mechanics) knows
  nothing about loans — it moves opaque JSON in and typed payloads out.
- **Domain** (`LoanEligibilityRequest`, `ProcessingResult`,
  `EligibilityEngine`, `LoanEventValidator`) knows nothing about
  Salesforce, CometD, or REST — `EligibilityEngine.Evaluate` takes a
  `LoanEligibilityRequest` and returns a `ProcessingResult`, full stop.
- **Wire-format translation** is isolated to exactly two places:
  `LoanEventMapper` (Salesforce JSON → domain) and `PublishClient`'s
  anonymous payload object (domain → Salesforce JSON). Nowhere else in the
  codebase references a `__c` field name.

`LoanEventPipeline` is the single seam that's allowed to know about both
"domain" and "orchestration" (map, validate, evaluate) but still does not
know about HTTP, CometD, or Salesforce field names — it operates purely in
terms of `JsonObject` in, `(LoanEligibilityRequest, ProcessingResult)` out.

When adding a feature, ask "which of these three worlds does this belong
to" and put it in the matching folder/class rather than adding a special
case to `Program.cs`.

---

## 23. Design Principles

Implicit in the code, not stated anywhere, but consistently followed:

1. **Minimize dependencies.** Zero third-party NuGet packages beyond
   `DotNetEnv` for the core subscribe/process/publish path — hand-rolled
   Bayeux client, hand-rolled JWT signing, hand-rolled console logger.
   Every one of these choices is explained in the README as deliberate.
2. **Fail loud at the boundary, degrade gracefully in the loop.** Startup
   config errors throw and crash immediately (§12). Runtime per-event
   errors are caught and logged so the process keeps running (§12).
   Connection errors retry indefinitely (§13).
3. **Small, single-purpose classes over generalized abstractions.** No
   generic "processor" or "handler" base class; no `IRequestHandler<T>`
   mediator pattern despite the CQRS-adjacent shape of the pipeline.
4. **Prefer explicit code to declarative/attribute-driven magic.** No
   AutoMapper, no FluentValidation, no `[Required]` — every transform and
   check is a visible line of C#.
5. **Config is data, read once.** No hot-reload, no `IOptionsMonitor`
   — `Config.FromEnvironment()` runs once at process start.
6. **One replica, one subscription.** The whole deployment model (Container
   Apps min=max=1 replicas) flows from CometD being a stateful, ordered,
   single-consumer-per-subscription protocol — never assume this service
   can be horizontally scaled without redesigning replay/checkpoint
   ownership.

---

## 24. Common Patterns

Reusable idioms to match when writing new code in this repo:

- **Local static helper functions inside a method**, used for small pure
  transforms scoped to one call site (`Config.FromEnvironment()`'s
  `Req`/`Opt`/`OptNullable`; `Program.cs`'s `CreateEventSubscriber` as a
  top-level `static` local function). Prefer this over a private method on
  the class when the helper is only relevant to one call site and doesn't
  need instance state.
- **Companion types declared in the producer's file**, not their own file
  (`SalesforceSession` in `JwtBearerAuthClient.cs`, `ValidationResult` in
  `LoanEventValidator.cs`).
- **Named tuple returns** for a small ad hoc multi-value result
  (`LoanEventPipeline.Process` returns `(LoanEligibilityRequest LoanEvent,
  ProcessingResult Result)`), instead of a new wrapper record.
- **`TryParse`-based, forgiving JSON extraction** in `LoanEventMapper`
  (`GetString`/`GetDecimal`/`GetInt32`/`GetDateTime` static helpers) that
  return `null`/a default instead of throwing on a malformed field —
  validation (not mapping) is where malformed/missing data becomes a
  user-facing error.
- **Retry-with-attempt-counter `for` loop**, not a recursive retry or a
  resilience library (`PublishClient`'s `for (var attempt = 1; attempt <=
  maxAttempts; attempt++)`).
- **Bracketed log tags** as the de facto "category" system, since
  `ILogger<T>`'s category (the type name) is already implicit via
  `SimpleConsoleLogger<T>` — the bracket tag adds a subsystem label at a
  finer grain than the type (see §14).
- **`ActivatorUtilities.CreateInstance<T>`** for any type needing a mix of
  DI-registered and runtime-only constructor arguments (§4).
- **Config-resolved field names instead of literals at the wire-format
  boundary.** `LoanEventMapper` and `PublishClient` both read/write
  Salesforce `__c` field names via `Config.IncomingField*`/
  `Config.OutgoingField*` instead of hardcoding them, specifically so a
  wrong guess about an org's actual field API name can be corrected with an
  env var, not a rebuild (see §5). If you add a new mapped field: add a
  `Config` property + `Opt(...)` default, don't hardcode the new field's
  literal name.

---

## 25. Libraries Used

Only two runtime NuGet dependencies today (see `LoanEventProcessor.csproj`):

| Package | Version | Purpose |
|---|---|---|
| `DotNetEnv` | 3.2.0 | Load `.env` into `Environment` variables at startup |
| `Microsoft.Extensions.Hosting` | 10.0.9 | Referenced but **not used** for its generic host — brought in by the Worker SDK template, no `Host.CreateApplicationBuilder`/`BackgroundService` anywhere |
| `Microsoft.Extensions.Logging` | 11.0.0-preview | Provides the `ILogger<T>` **interfaces** only — the console *provider* is replaced by `SimpleConsoleLogger<T>` |
| `Microsoft.VisualStudio.Azure.Containers.Tools.Targets` | 1.23.0 | Visual Studio Docker tooling/build targets, not a runtime dependency |

Everything else — HTTP, JSON, cryptography, DI container — comes from the
.NET base class library (`System.Net.Http`, `System.Text.Json`,
`System.Security.Cryptography`, `Microsoft.Extensions.DependencyInjection`).

A gRPC/Protobuf-based Salesforce Pub/Sub API client (`Grpc.Net.Client`,
`Google.Protobuf`, `Grpc.Tools`, plus `.proto` files) was previously added
and then fully removed from this project at the user's request — if you
ever see references to Pub/Sub API packages reappear, confirm with the user
before reintroducing that dependency footprint; it is a deliberate
past decision, not an oversight, that the project currently has zero gRPC
dependencies.

---

## 26. Important Decisions

Documented (in README and/or arrived at through direct instruction) design
choices that should be treated as constraints, not defaults to reconsider:

1. **Zero third-party CometD/Salesforce SDK.** Hand-rolled Bayeux client
   and JWT signing, explicitly to avoid an upstream dependency going stale
   or being abandoned.
2. **Single replica, no autoscaling** — CometD subscription is inherently
   single-consumer/stateful.
3. **`IEventSubscriber` exists for extensibility but has one implementation.**
   A second transport (Pub/Sub API/gRPC) was built and then explicitly
   removed — the abstraction stays, the implementation doesn't. Don't
   re-add a second transport implementation speculatively.
4. **File-based replay checkpoint is a known, accepted limitation** for the
   current (dev/single-instance) deployment stage — not yet swapped for a
   durable store, per the README's own "Production hardening" section.
5. **Replay checkpoint only advances after a successful publish** — this
   is the entire failure-recovery/redelivery strategy; there is no
   separate dead-letter mechanism today.
6. **`SF_AUTH_MODE` currently only supports `"jwt"`** in practice, despite
   `Config` having a `ClientSecret` field suggesting a client-credentials
   or web-server OAuth flow was considered.
7. **The business rule matrix in `EligibilityEngine`** (§10) — thresholds,
   the "DTI 35–50% + high score = Rejected" branch, the loan-amount
   downgrade rule — encodes actual lending policy. Never adjust these
   values/branches as a "cleanup" or "bug fix" without explicit business
   confirmation; from a pure-code perspective the DTI 35–50%/high-score
   rejection looks like it could be a bug, but treat it as intentional
   unless told otherwise.
8. **Salesforce field API names are `Config`-driven, not literals.** Both
   `LoanEventMapper`'s inbound field reads and `PublishClient`'s outbound
   payload keys resolve from `Config.IncomingField*`/`Config.OutgoingField*`
   env vars rather than being hardcoded (§5, §11, §18). This deviates from
   this document's general §19/§20 guidance that wire-format literals stay
   inline in code — the deviation was necessary because the field names
   guessed during initial development did not match the real org schema
   (`Applicant_Name__c` and `Reason__c` both had to be corrected after a
   live test against Salesforce), and hardcoding a fix would require a
   rebuild every time an org's schema differs. Treat this as a deliberate,
   permanent departure from "no config for wire-format literals" for this
   one category of value — do not revert it to satisfy the general rule.

---

## 27. Things That Should Never Be Changed Without Understanding the Architecture

- **The order of operations in `Program.cs`'s `onEvent` callback**
  (`Map → Validate → Evaluate → Publish → Set(replayId)`, all inside one
  `try`) — reordering `Set(replayId)` to happen before publish would break
  the at-least-once redelivery guarantee described in §12/§15.
- **`getReplayId` being passed as `Func<long>` into `ConnectLoopAsync`**,
  not a captured value — changing this to a snapshot value would break
  resubscription-after-failure using a stale checkpoint.
- **The three-way retry/backoff distinction in `PublishClient` vs.
  `CometDClient`** (bounded vs. unbounded — see §13) — collapsing them to
  one shared retry policy would change operational behavior significantly
  (either the worker would give up on transient network blips, or a single
  bad event could retry forever and starve the queue).
- **`CometDClient`'s three-branch exception handling** in `ConnectLoopAsync`
  (cancellation vs. transport failure vs. unsuccessful `/meta/connect`) —
  each has different recovery semantics (see §7); collapsing them into one
  generic `catch (Exception)` would lose the re-handshake/re-subscribe
  behavior needed after a transport failure.
- **`Config.FromEnvironment()`'s required-field validation** — it is the
  only gate ensuring the process doesn't start in a half-configured state;
  don't make required fields optional to "make local dev easier" without
  understanding which fields are genuinely load-bearing at runtime (e.g.
  `JwtPrivateKeyPath` when `SF_AUTH_MODE=jwt`).
- **`EligibilityEngine`'s constants and switch-expression branches** — see
  §26, point 7. This is production lending policy encoded as code.
- **The `LoanEligibilityRequest.ReplayId` field and its use as the
  checkpoint value** — it comes from the *individual event's* replay ID
  (`data.event.replayId`), not a monotonic "latest seen" counter tracked
  elsewhere; if a future change processes events out of order or in
  parallel, naively calling `Set(loanEvent.ReplayId)` per event could move
  the checkpoint backward. The current strictly-sequential long-poll loop
  makes this safe; parallelizing event processing would not be, without
  additional design.
- **Deployment replica count** (`--min-replicas 1 --max-replicas 1`) — see
  §16/§23. Do not suggest scaling this out without first redesigning
  subscription ownership and replay-checkpoint concurrency.

---

## 28. AI Coding Guidelines for Contributing to This Repository

When asked to add or modify functionality in this repository:

1. **Match the existing folder/namespace pattern** (§3) — a new capability
   gets its own folder named for its noun, with `internal sealed class`
   types inside, one primary type per file (companion types allowed in the
   same file per §6/§9/§24).
2. **Reuse `Config.FromEnvironment()`'s helper functions** (`Req`/`Opt`/
   `OptNullable`/`*PicklistValues`) for any new environment-variable-backed
   setting — don't call `Environment.GetEnvironmentVariable` directly
   elsewhere, and don't introduce `IConfiguration`/`appsettings.json`
   binding for Salesforce/business settings.
3. **Register new services in `Program.cs`'s `ServiceCollection` as
   singletons**, unless the service needs runtime-only constructor
   arguments — in that case, use `ActivatorUtilities.CreateInstance<T>`
   (§4), matching how `CometDClient` is constructed.
4. **Keep transport, domain, and wire-format translation separate** (§22)
   — new Salesforce field mappings belong in `LoanEventMapper` or
   `PublishClient`'s payload construction, never inline in
   `EligibilityEngine`/`LoanEventValidator`. **The field name string itself
   belongs in `Config` as a new `IncomingField*`/`OutgoingField*` property
   with an `Opt(...)` default** (§5, §26.8), not as a literal in the
   mapping code — this was a direct fix for wrong field-name guesses
   discovered against a real org, and the pattern should be followed for
   any new mapped field.
5. **Do not add a second `IEventSubscriber` implementation, retry library,
   validation framework, mapping library, or logging provider** unless the
   user explicitly asks — the project's zero/near-zero dependency stance
   is a stated, deliberate choice (§19, §25, §26), not a gap to fill
   proactively.
6. **Preserve the error-handling boundaries described in §12/§27** — new
   per-event processing steps should be added inside the existing
   `onEvent` try/catch chain in `Program.cs` (or inside
   `LoanEventPipeline.Process`, if the step belongs to the map/validate/
   evaluate sequence), not wrapped in their own separate exception
   handling that could advance the replay checkpoint prematurely.
7. **Never change `EligibilityEngine`'s thresholds, branches, or the loan-
   amount downgrade rule** as a refactor or "obvious fix" — treat any
   change there as a business-policy change requiring explicit
   confirmation from the user, and call out the specific rule being
   changed when you do.
8. **When adding logging, use `ILogger<T>` with structured placeholders
   and a bracketed subsystem tag** matching the existing vocabulary style
   (§14), not `Console.WriteLine` (with the one existing exception in
   `JwtBearerAuthClient` being legacy, not a pattern to repeat) and not a
   new logging framework.
9. **If you touch `Program.cs`'s composition root**, keep it as top-level
   statements with a plain `ServiceCollection` — do not migrate to
   `Host.CreateApplicationBuilder`/`BackgroundService` unless the user
   explicitly asks for that restructuring, since it changes the
   cancellation/shutdown model currently owned by `Console.CancelKeyPress`
   + `CancellationTokenSource`.
10. **Verify with `dotnet build`** after any change — the project restores
    from nuget.org and currently builds cleanly with two pre-existing,
    unrelated warnings (`CS8633` in `SimpleConsoleLogger`, `SYSLIB0057` in
    `JwtBearerAuthClient`); don't treat fixing those as in-scope for
    unrelated feature work unless asked.
11. **If a design decision here looks wrong or inconsistent** (e.g. the
    Dockerfile's project-name mismatch in §17, `Config.cs`'s namespace
    living outside `.Models` despite its folder in §3, the bare
    `Console.WriteLine` in `JwtBearerAuthClient` in §14) — flag it to the
    user rather than silently fixing it as a drive-by change alongside
    unrelated work.
