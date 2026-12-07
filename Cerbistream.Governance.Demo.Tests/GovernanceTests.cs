using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Cerbi.Governance;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

public class CustomWebApplicationFactory : WebApplicationFactory<Program>
{
}

public class GovernanceTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly HttpClient _client;

    public GovernanceTests(CustomWebApplicationFactory factory)
    {
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
    }

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var response = await _client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GovernanceProfile_ReturnsCanonicalProfile()
    {
        var response = await _client.GetAsync("/governance/profile");
        response.EnsureSuccessStatusCode();
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(document.TryGetProperty("name", out var name) || document.TryGetProperty("Name", out name));
        Assert.Equal("default", name.GetString(), ignoreCase: true);

        Assert.True(
            document.TryGetProperty("appName", out _) || document.TryGetProperty("AppName", out _),
            "Canonical profile should include appName.");
        Assert.True(
            document.TryGetProperty("version", out _) || document.TryGetProperty("Version", out _),
            "Canonical profile should include version.");
        Assert.True(
            document.TryGetProperty("fieldSeverities", out _) || document.TryGetProperty("FieldSeverities", out _),
            "Canonical profile should include fieldSeverities.");
        Assert.False(
            document.TryGetProperty("LoggingProfiles", out _),
            "Canonical profile must not use the legacy LoggingProfiles wrapper.");
    }

    [Fact]
    public void GovernanceConfigFiles_Are_Copied_To_Output()
    {
        var baseDirectory = AppContext.BaseDirectory;
        Assert.True(File.Exists(Path.Combine(baseDirectory, "config", "cerbi_governance.json")));
        Assert.True(File.Exists(Path.Combine(baseDirectory, "config", "governance-policy.json")));
    }

    [Fact]
    public void CanonicalProfile_Redacts_Pii_And_Flags_Violations()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "config", "cerbi_governance.json");
        var source = new FileGovernanceSource(path);
        var validator = new RuntimeGovernanceValidator(() => true, "default", source);

        var record = new Dictionary<string, object>
        {
            ["topic"] = "user-data",
            ["email"] = "a@b.com",
            ["ssn"] = "111-11-1111",
            ["password"] = "secret"
        };

        validator.ValidateInPlace(record);

        Assert.Equal("[REDACTED]", record["ssn"]?.ToString());
        Assert.Equal("[REDACTED]", record["password"]?.ToString());
        Assert.Equal("a@b.com", record["email"]?.ToString());

        Assert.True(record.TryGetValue("GovernanceViolations", out var violationsObj));
        var violations = ((System.Collections.IEnumerable)violationsObj!)
            .Cast<object>()
            .Select(v => v.ToString() ?? string.Empty)
            .ToList();

        Assert.Contains(violations, v => v.Contains("ssn", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(violations, v => v.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Event_Allows_When_No_Violations()
    {
        var response = await PostEvent(new EventRequest
        {
            Topic = "user-data",
            Metadata = new Dictionary<string, object>
            {
                ["email"] = "a@b.com"
            }
        }, userRole: "Compliance");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var decision = await response.Content.ReadFromJsonAsync<GovernanceDecisionResponse>();
        Assert.NotNull(decision);
        Assert.True(decision!.Allowed);
        Assert.Empty(decision.Violations);
    }

    [Fact]
    public async Task Event_Forbidden_When_Governance_Violation()
    {
        const string passwordSentinel = "CerbiTestPwd-4e8a1c02";
        const string ssnSentinel = "999-88-7777";
        const string apiKeySentinel = "CerbiTestApiKey-6d0b9f44";

        var response = await PostEvent(new EventRequest
        {
            Topic = "user-data",
            Metadata = new Dictionary<string, object>
            {
                ["password"] = passwordSentinel,
                ["ssn"] = ssnSentinel,
                ["apiKey"] = apiKeySentinel,
                ["email"] = "a@b.com"
            }
        }, userRole: "Support");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(passwordSentinel, raw);
        Assert.DoesNotContain(ssnSentinel, raw);
        Assert.DoesNotContain(apiKeySentinel, raw);

        var decision = await response.Content.ReadFromJsonAsync<GovernanceDecisionResponse>();
        Assert.NotNull(decision);
        Assert.False(decision!.Allowed);
        Assert.NotEmpty(decision.Violations);
        Assert.Contains(decision.Violations, v => v.Contains("password", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(decision.Violations, v => v.Contains("ssn", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(decision.Violations, v => v.Contains("apiKey", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(decision.RedactedRecord);
        Assert.Equal("[REDACTED]", decision.RedactedRecord!["password"]?.ToString());
        Assert.Equal("[REDACTED]", decision.RedactedRecord["ssn"]?.ToString());
        Assert.Equal("[REDACTED]", decision.RedactedRecord["apiKey"]?.ToString());
    }

    [Fact]
    public async Task Event_BadRequest_When_Topic_Missing()
    {
        var response = await PostEvent(new EventRequest { Topic = "" }, userRole: "Compliance");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Event_Keeps_Request_Identity_When_Metadata_Tries_To_Overwrite()
    {
        var response = await PostEvent(new EventRequest
        {
            Topic = "user-data",
            Metadata = new Dictionary<string, object>
            {
                ["topic"] = "forged-topic",
                ["userRole"] = "forged-role",
                ["email"] = "a@b.com"
            }
        }, userRole: "Compliance");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var decision = await response.Content.ReadFromJsonAsync<GovernanceDecisionResponse>();
        Assert.NotNull(decision);
        Assert.Equal("user-data", decision!.Topic);
        Assert.Equal("user-data", decision.RedactedRecord!["topic"]?.ToString());
        Assert.Equal("Compliance", decision.RedactedRecord["userRole"]?.ToString());
    }

    [Fact]
    public async Task Event_Includes_Custom_Governed_Field_In_RedactedRecord()
    {
        var response = await PostEvent(new EventRequest
        {
            Topic = "user-data",
            Metadata = new Dictionary<string, object>
            {
                ["token"] = "CerbiCustomToken-aa11bb22",
                ["email"] = "a@b.com"
            }
        }, userRole: "Support");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var decision = await response.Content.ReadFromJsonAsync<GovernanceDecisionResponse>();
        Assert.NotNull(decision);
        Assert.False(decision!.Allowed);
        Assert.Contains(decision.Violations, v => v.Contains("token", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("[REDACTED]", decision.RedactedRecord!["token"]?.ToString());
    }

    private async Task<HttpResponseMessage> PostEvent(EventRequest request, string userRole)
    {
        using var message = JsonContent.Create(request);
        message.Headers.Add("x-user-role", userRole);
        return await _client.PostAsync("/event", message);
    }
}
