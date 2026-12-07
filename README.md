# CerbiStream Governance Demo

ASP.NET minimal API that shows CerbiStream logging governance with PII redaction and runtime violation tagging.

First-time visitors: restore, run, hit `/event` with a password/ssn payload, and watch the console redact those fields while the API returns `403` with `GovernanceViolations`.

## Packages

| Package | Version |
| --- | --- |
| CerbiStream | **2.0.127** (latest published; bump to **2.1.0** when it ships) |
| Cerbi.Governance.Runtime | **2.0.43** |

Targets: `net8.0`, `net9.0`.

## Canonical governance profile

`config/cerbi_governance.json` uses the flat Dashboard/`Cerbi.Governance.Runtime` Profile shape (not the legacy `LoggingProfiles` wrapper):

```json
{
  "name": "default",
  "appName": "Cerbistream.Governance.Demo",
  "version": "1.0.0",
  "status": "Published",
  "allowRelax": false,
  "requiredFields": ["topic"],
  "disallowedFields": ["password", "ssn", "creditCard", "secret", "token", "apiKey"],
  "fieldSeverities": {
    "password": "Forbidden",
    "ssn": "Forbidden",
    "creditCard": "Forbidden",
    "secret": "Forbidden",
    "token": "Forbidden",
    "apiKey": "Forbidden"
  }
}
```

Override the file with `CERBI_GOVERNANCE_PATH` if needed. `config/governance-policy.json` is an older topic-policy sample kept for reference only.

## Host setup

Matches the CerbiStream README (`builder.Logging.AddCerbiStream(...)`), with the inner logger factory pointing at console so governance covers console output:

```csharp
builder.Logging.ClearProviders();
builder.Logging.AddCerbiStream(options => options
    .EnableDeveloperMode()
    .WithGovernanceProfile("default")
    .WithGovernanceConfigPath(cerbiGovernancePath)
    .WithInnerFactoryProvider(() => LoggerFactory.Create(b =>
        b.AddConsole().SetMinimumLevel(LogLevel.Information))));
```

`POST /event` also runs `RuntimeGovernanceValidator.ValidateInPlace` so the HTTP response surfaces the same redaction and violation metadata.

## Endpoints

| Method | Path | Purpose |
| --- | --- | --- |
| `GET` | `/healthz` | Readiness |
| `GET` | `/governance/profile` | Loaded canonical profile |
| `POST` | `/event` | Validate metadata; `200` allowed / `403` violations. Requires `x-user-role`. |
| UI | `/swagger` | Explore the API |

## Run locally

```bash
dotnet restore Cerbistream.Governance.Demo.API.sln
dotnet build Cerbistream.Governance.Demo.API.sln
dotnet test Cerbistream.Governance.Demo.API.sln
dotnet run --project Cerbistream.Governance.Demo/Cerbistream.Governance.Demo.csproj --framework net8.0 --urls http://127.0.0.1:5138
```

Open Swagger at `http://127.0.0.1:5138/swagger`.

## Sample requests and expected output

### Allowed (no forbidden fields)

```bash
curl -s -X POST http://127.0.0.1:5138/event \
  -H 'Content-Type: application/json' \
  -H 'x-user-role: Compliance' \
  -d '{"topic":"user-data","metadata":{"email":"a@b.com"}}'
```

Expected HTTP `200`:

```json
{
  "topic": "user-data",
  "allowed": true,
  "reason": "Governed and accepted",
  "violations": [],
  "redactedRecord": {
    "topic": "user-data",
    "userRole": "Compliance",
    "email": "a@b.com",
    "GovernanceProfileUsed": "default",
    "GovernanceEnforced": true
  }
}
```

Console (governed) looks like:

```text
info: GovernanceDemo[1001]
      Governance evaluated topic=user-data userRole=Compliance email=a@b.com password= ssn=
```

### Violation + PII redaction

```bash
curl -s -X POST http://127.0.0.1:5138/event \
  -H 'Content-Type: application/json' \
  -H 'x-user-role: Support' \
  -d '{"topic":"user-data","metadata":{"email":"a@b.com","ssn":"111-11-1111","password":"secret"}}'
```

Expected HTTP `403` (abbreviated):

```json
{
  "topic": "user-data",
  "allowed": false,
  "reason": "Governance violations present",
  "violations": [
    "Forbidden: ssn",
    "Forbidden: password"
  ],
  "redactedRecord": {
    "topic": "user-data",
    "email": "a@b.com",
    "password": "[REDACTED]",
    "ssn": "[REDACTED]",
    "GovernanceViolations": [ "Forbidden: ssn", "Forbidden: password" ]
  }
}
```

Console shows structured fields redacted before they leave the process (`***REDACTED***` plus violation tags):

```text
info: GovernanceDemo[1001]
      {"topic":"user-data","userRole":"Support","email":"a@b.com","password":"***REDACTED***","ssn":"***REDACTED***","GovernanceViolations":[...],"GovernanceDecision":"redacted","EnforcementAction":"redact"}
```

## Tests / smoke checks

`Cerbistream.Governance.Demo.Tests` covers:

- `/healthz`
- canonical `/governance/profile` shape (`name`, `appName`, `version`, `fieldSeverities`; no `LoggingProfiles`)
- allow and deny `/event` paths, including redacted fields in the `403` body
- a direct runtime smoke check that `ssn` / `password` become `[REDACTED]` with violation tags
- config files copied to the build output

## Notes

- CerbiStream **2.1.0** was not published on NuGet at the time of this update; the demo pins **2.0.127** and should be bumped when 2.1.0 is available.
- Do not mix root-level canonical Profile markers with a `LoggingProfiles` wrapper in the same file; Runtime rejects that ambiguous shape.
