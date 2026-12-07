using Cerbi.Governance;
using CerbiStream.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System.Collections;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

// Canonical flat profile path (override with CERBI_GOVERNANCE_PATH when deploying)
var cerbiGovernancePath = Environment.GetEnvironmentVariable("CERBI_GOVERNANCE_PATH")
    ?? Path.Combine(AppContext.BaseDirectory, "config", "cerbi_governance.json");

if (!File.Exists(cerbiGovernancePath))
{
    throw new FileNotFoundException(
        $"Cerbi governance profile not found at '{cerbiGovernancePath}'. Set CERBI_GOVERNANCE_PATH or copy config/cerbi_governance.json.",
        cerbiGovernancePath);
}

// Host setup matching the CerbiStream README: AddCerbiStream() with governance covering
// the app's console (and any other sinks registered on the inner factory).
builder.Logging.ClearProviders();
builder.Logging.AddCerbiStream(options => options
    .EnableDeveloperMode()
    .WithGovernanceProfile("default")
    .WithGovernanceConfigPath(cerbiGovernancePath)
    .WithInnerFactoryProvider(() => LoggerFactory.Create(b =>
        b.AddConsole().SetMinimumLevel(LogLevel.Information))));

// Runtime validator for request-time annotation (hot-reloads when the profile file changes).
// Use the one-argument FileGovernanceSource constructor for a root-level canonical Profile.
var governanceSource = new FileGovernanceSource(cerbiGovernancePath);
var validator = new RuntimeGovernanceValidator(
    isEnabled: () => true,
    profileName: "default",
    source: governanceSource,
    plugins: Array.Empty<IRuntimeGovernancePlugin>());

builder.Services.AddSingleton(validator);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddProblemDetails();

var app = builder.Build();

app.UseExceptionHandler();
app.UseHttpsRedirection();
app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }))
    .WithName("Health")
    .WithTags("Health");

// Expose the active canonical Cerbi governance profile
app.MapGet("/governance/profile", () =>
{
    var profile = governanceSource.Load();
    return profile is null
        ? Results.NotFound("Governance profile not found")
        : Results.Ok(profile);
}).WithName("GetGovernanceProfile")
  .WithTags("Governance");

// Demo endpoint: flattens metadata, validates via Cerbi runtime, logs through CerbiStream, allow/deny.
app.MapPost("/event", (
    [FromHeader(Name = "x-user-role")] string? userRole,
    [FromBody] EventRequest request,
    RuntimeGovernanceValidator validator,
    ILoggerFactory loggerFactory) =>
{
    if (request is null)
    {
        return Results.BadRequest("Request body is required.");
    }

    if (string.IsNullOrWhiteSpace(request.Topic))
    {
        return Results.BadRequest("Topic is required.");
    }

    request.Metadata ??= new Dictionary<string, object>();

    if (string.IsNullOrWhiteSpace(userRole))
    {
        return Results.BadRequest("Header 'x-user-role' is required.");
    }

    // Flatten metadata so governance rules apply to fields like password / ssn.
    // Keep request-derived topic and header-derived userRole authoritative.
    var record = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
    {
        ["topic"] = request.Topic,
        ["userRole"] = userRole
    };

    foreach (var kvp in request.Metadata)
    {
        if (string.Equals(kvp.Key, "topic", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(kvp.Key, "userRole", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        record[kvp.Key] = kvp.Value;
    }

    validator.ValidateInPlace(record);

    var violations = ExtractViolations(record);
    var relaxed = record.TryGetValue("GovernanceRelaxed", out var relaxedObj) && relaxedObj is bool b && b;

    // Log through CerbiStream so console output shows redaction + violation tags.
    // Use request/header identity (not metadata) and scrub log-control characters.
    var logger = loggerFactory.CreateLogger("GovernanceDemo");
    var logState = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
    {
        ["topic"] = ScrubLogValue(request.Topic),
        ["userRole"] = ScrubLogValue(userRole)
    };
    foreach (var key in new[] { "email", "password", "ssn", "creditCard", "secret", "token", "apiKey" })
    {
        if (record.TryGetValue(key, out var value))
        {
            logState[key] = ScrubLogValue(value);
        }
    }

    if (record.TryGetValue("GovernanceViolations", out var govViolations))
    {
        logState["GovernanceViolations"] = govViolations;
    }

    logger.Log(
        LogLevel.Information,
        new EventId(1001, "GovernanceEvaluated"),
        logState,
        exception: null,
        formatter: static (state, _) =>
        {
            var topic = state.TryGetValue("topic", out var t) ? t : "";
            var role = state.TryGetValue("userRole", out var r) ? r : "";
            var email = state.TryGetValue("email", out var e) ? e : null;
            var password = state.TryGetValue("password", out var p) ? p : null;
            var ssn = state.TryGetValue("ssn", out var s) ? s : null;
            return $"Governance evaluated topic={topic} userRole={role} email={email} password={password} ssn={ssn}";
        });

    if (violations.Count > 0 && !relaxed)
    {
        return Results.Json(
            new GovernanceDecisionResponse(
                request.Topic,
                Allowed: false,
                Reason: "Governance violations present",
                Violations: violations,
                RedactedRecord: SanitizeForResponse(record)),
            statusCode: StatusCodes.Status403Forbidden);
    }

    return Results.Ok(new GovernanceDecisionResponse(
        request.Topic,
        Allowed: true,
        Reason: "Governed and accepted",
        Violations: violations,
        RedactedRecord: SanitizeForResponse(record)));
})
.Produces<GovernanceDecisionResponse>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces<GovernanceDecisionResponse>(StatusCodes.Status403Forbidden)
.WithName("EvaluateEvent")
.WithTags("Governance");

app.Run();

static List<string> ExtractViolations(Dictionary<string, object> record)
{
    if (!record.TryGetValue("GovernanceViolations", out var raw) || raw is null)
    {
        return new List<string>();
    }

    if (raw is IEnumerable enumerable and not string)
    {
        return enumerable.Cast<object?>()
            .Where(x => x is not null)
            .Select(x => x!.ToString() ?? string.Empty)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    var single = raw.ToString();
    return string.IsNullOrWhiteSpace(single)
        ? new List<string>()
        : new List<string> { single };
}

static Dictionary<string, object?> SanitizeForResponse(Dictionary<string, object> record)
{
    // Include every governed top-level field after validation so custom profile
    // forbidden fields still appear in redactedRecord, not only a hard-coded list.
    var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    foreach (var kvp in record)
    {
        if (kvp.Value is IDictionary)
        {
            // Skip nested maps (e.g. accidental metadata dumps); keep scalars/lists.
            continue;
        }

        result[kvp.Key] = kvp.Value;
    }

    return result;
}

static object ScrubLogValue(object? value)
{
    if (value is null)
    {
        return string.Empty;
    }

    if (value is not string text)
    {
        return value;
    }

    var builder = new StringBuilder(text.Length);
    foreach (var ch in text)
    {
        builder.Append(ch switch
        {
            '\r' or '\n' or '\u2028' or '\u2029' => ' ',
            _ => ch
        });
    }

    return builder.ToString();
}

public class EventRequest
{
    public string Topic { get; set; } = string.Empty;

    public Dictionary<string, object>? Metadata { get; set; }
}

public record GovernanceDecisionResponse(
    string Topic,
    bool Allowed,
    string Reason,
    List<string> Violations,
    Dictionary<string, object?> RedactedRecord);

public partial class Program { }
