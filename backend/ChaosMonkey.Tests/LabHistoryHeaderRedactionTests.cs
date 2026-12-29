using System.Text.Json;
using ChaosMonkey.Api.Agents;
using ChaosMonkey.Api.Enterprise;
using ChaosMonkey.Api.Lab;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Tests;

public sealed class LabHistoryHeaderRedactionTests : IDisposable
{
    private const string Admin = "operator-key-000001";
    private readonly string _folder = Directory.CreateTempSubdirectory("lab-history-headers-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Short_credential_header_is_redacted_without_corrupting_short_profile_configuration()
    {
        const string ordinaryConfig = "prod", shortCredential = "xy7Q!";
        var gateway = new LabGatewayOptions
        {
            Agents =
            [
                new AgentProfile
                {
                    Endpoint = "https://agent.example/test",
                    Headers = { ["X-Tenant"] = ordinaryConfig, ["X-Api-Key"] = shortCredential }
                }
            ]
        };
        var history = new LabHistory(
            Options.Create(new LabHistoryOptions { Path = _folder }),
            Options.Create(new EnterpriseOptions { ApiKey = Admin }),
            NullLogger<LabHistory>.Instance,
            Options.Create(gateway));
        var definition = new ExperimentDefinition
        {
            SchemaVersion = 1,
            Name = "Header redaction",
            Scenario = $"tenant={ordinaryConfig}; opaque={shortCredential}"
        };

        history.Record(new("header-test", DateTimeOffset.UnixEpoch, definition, "pass", []),
            new("ada", EnterpriseRoles.Editor));

        using var document = JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(_folder, "*.json"))));
        var scenario = document.RootElement.GetProperty("entry").GetProperty("definition").GetProperty("scenario").GetString()!;
        Assert.Contains($"tenant={ordinaryConfig}", scenario);
        Assert.DoesNotContain(shortCredential, scenario);
    }

    [Fact]
    public void Partially_json_and_percent_encoded_configured_header_is_redacted()
    {
        const string credential = "enterprise/key+\"quoted\"";
        const string mixed = @"prefix-\u0065nterprise\/key%2B%22quoted%22-suffix";
        var gateway = new LabGatewayOptions
        {
            Agents =
            [
                new AgentProfile
                {
                    Endpoint = "https://agent.example/test",
                    Headers = { ["X-Api-Key"] = credential }
                }
            ]
        };
        var history = new LabHistory(
            Options.Create(new LabHistoryOptions { Path = _folder }),
            Options.Create(new EnterpriseOptions { ApiKey = Admin }),
            NullLogger<LabHistory>.Instance,
            Options.Create(gateway));
        var definition = new ExperimentDefinition
        {
            SchemaVersion = 1,
            Name = "Mixed encoding",
            Scenario = $"opaque={mixed}"
        };

        history.Record(new("mixed-encoding", DateTimeOffset.UnixEpoch, definition, "pass", []),
            new("ada", EnterpriseRoles.Editor));

        using var document = JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(_folder, "*.json"))));
        var scenario = document.RootElement.GetProperty("entry").GetProperty("definition").GetProperty("scenario").GetString()!;
        Assert.Equal("opaque=prefix-[REDACTED]-suffix", scenario);
    }
}
