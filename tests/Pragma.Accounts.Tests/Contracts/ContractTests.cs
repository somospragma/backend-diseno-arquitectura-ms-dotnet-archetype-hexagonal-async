using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Model.Sensitive;
using Pragma.Accounts.Infrastructure.Api;
using Pragma.Accounts.Infrastructure.Persistence;
using Pragma.Accounts.Tests.Api;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Contracts;

/// <summary>
/// Contract tests: the committed OpenAPI document and the event JSON Schema must match what the code
/// generates. A breaking change cannot slip in unnoticed; to accept an intentional change regenerate with
/// UPDATE_CONTRACTS=1 and review the diff (see docs/api-compatibility.md).
/// </summary>
public sealed class ContractTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static string Pretty(JsonNode node) => node.ToJsonString(Indented).ReplaceLineEndings("\n") + "\n";

    private static void AssertMatchesCommittedFile(string relativePath, string actual)
    {
        var path = RepoPaths.Combine(relativePath.Split('/'));
        if (RepoPaths.UpdateContracts)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual);
        }

        Assert.True(File.Exists(path), $"{relativePath} is missing: generate it with UPDATE_CONTRACTS=1 dotnet test");
        Assert.True(
            File.ReadAllText(path).ReplaceLineEndings("\n") == actual,
            $"{relativePath} is out of date. Review the change and regenerate with UPDATE_CONTRACTS=1 dotnet test.");
    }

    private async Task<JsonNode> GeneratedOpenApi()
    {
        var json = await factory.CreateClient().GetStringAsync(ApiServiceCollectionExtensions.OpenApiDocumentPath, _ct);
        var document = JsonNode.Parse(json)!.AsObject();

        // The server URL depends on the host that served the document: not part of the contract.
        document.Remove("servers");
        return document;
    }

    [Fact]
    public async Task OpenApiDocument_MatchesTheCommittedSpecification() =>
        AssertMatchesCommittedFile("docs/openapi/openapi.v1.json", Pretty(await GeneratedOpenApi()));

    [Fact]
    public async Task OpenApiDocument_IsVersion31_DocumentsSecurityAndEveryOperation()
    {
        var document = await GeneratedOpenApi();

        Assert.StartsWith("3.1", document["openapi"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("v1", document["info"]!["version"]!.GetValue<string>());
        Assert.NotNull(document["components"]!["securitySchemes"]!["Bearer"]);
        var operations = document["paths"]!.AsObject()
            .SelectMany(p => p.Value!.AsObject().Select(m => $"{m.Key.ToUpperInvariant()} {p.Key}"))
            .ToList();
        Assert.Contains("GET /api/v1/accounts", operations);
        Assert.Contains("POST /api/v1/accounts", operations);
        Assert.Contains("PUT /api/v1/accounts/{id}", operations);
        Assert.Contains("PATCH /api/v1/accounts/{id}", operations);
        Assert.Contains("DELETE /api/v1/accounts/{id}", operations);
        Assert.Contains("GET /api/v1/accounts/{id}/credit-score", operations);
    }

    [Fact]
    public async Task OpenApiDocument_NeverExposesTheRawEmailExample()
    {
        var text = (await GeneratedOpenApi()).ToJsonString();

        Assert.DoesNotContain("@example.com", text, StringComparison.Ordinal);
    }

    private static JsonNode BuildEventSchema()
    {
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (context, node) =>
            {
                if (node is not JsonObject obj)
                {
                    return node;
                }

                if (context.PropertyInfo is { Name: "type" })
                {
                    obj["enum"] = new JsonArray(AccountEventTypes.Created, AccountEventTypes.Updated, AccountEventTypes.Deleted);
                }

                if (context.PropertyInfo is { Name: "schemaVersion" })
                {
                    obj["const"] = AccountEvent.CurrentSchemaVersion;
                }

                if (context.PropertyInfo is { Name: "accountId" or "eventId" })
                {
                    obj["minLength"] = 1;
                    obj["maxLength"] = 64;
                }

                if (context.TypeInfo.Type == typeof(AccountEvent))
                {
                    obj["additionalProperties"] = false;
                    obj["title"] = "AccountEvent";
                    obj["description"] = "Domain event about an account (schema version 1).";
                }

                return node;
            },
        };
        var schema = JsonSchemaExporter.GetJsonSchemaAsNode(WebOptions, typeof(AccountEvent), exporter).AsObject();
        var withHeader = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = "https://schemas.pragma.co/accounts/account-event.v1.schema.json",
        };
        foreach (var (name, value) in schema.ToList())
        {
            schema.Remove(name);
            withHeader[name] = value;
        }

        return withHeader;
    }

    [Fact]
    public void EventJsonSchema_MatchesTheCommittedContract()
    {
        var schema = BuildEventSchema();

        AssertMatchesCommittedFile("docs/schemas/account-event.v1.schema.json", Pretty(schema));
    }

    [Fact]
    public void EventPayload_ContainsEveryRequiredPropertyOfTheSchema()
    {
        var committed = JsonNode.Parse(File.ReadAllText(RepoPaths.Combine("docs", "schemas", "account-event.v1.schema.json")))!;
        var payload = JsonSerializer.SerializeToNode(
            new AccountEvent("acc-1", "evt-1", AccountEventTypes.Created, TestData.Now), WebOptions)!.AsObject();

        var required = committed["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        var declared = committed["properties"]!.AsObject().Select(p => p.Key).ToList();

        Assert.All(required, name => Assert.True(payload.ContainsKey(name), $"payload lacks required property {name}"));
        Assert.Equal(declared.Order(), payload.Select(p => p.Key).Order());
        Assert.Equal(AccountEvent.CurrentSchemaVersion, payload["schemaVersion"]!.GetValue<string>());
    }

    [Fact]
    public void SchemaVersionConstant_MatchesTheMajorVersionOfTheSchemaFileName() =>
        Assert.StartsWith("1.", AccountEvent.CurrentSchemaVersion, StringComparison.Ordinal);

    [Fact]
    public void AsyncApi_DocumentsEveryEventTypeAndTheSchemaVersion()
    {
        var text = File.ReadAllText(RepoPaths.Combine("docs", "asyncapi.yaml"));

        Assert.Contains("asyncapi: ", text, StringComparison.Ordinal);
        foreach (var type in new[] { AccountEventTypes.Created, AccountEventTypes.Updated, AccountEventTypes.Deleted })
        {
            Assert.Contains(type, text, StringComparison.Ordinal);
        }

        Assert.Contains("schemaVersion", text, StringComparison.Ordinal);
        Assert.Contains("account-event.v1.schema.json", text, StringComparison.Ordinal);
    }
}

/// <summary>Documentation and configuration parity: .env.example, README and appsettings cannot drift apart.</summary>
public sealed partial class DocumentationParityTests
{
    private static readonly string[] NotExposedAsEnvironmentVariables = ["Logging", "AllowedHosts"];
    private static readonly string[] ExternalVariables = ["ASPNETCORE_ENVIRONMENT", "ASPNETCORE_HTTP_PORTS", "OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_SERVICE_NAME", "APPLICATIONINSIGHTS_CONNECTION_STRING"];

    private static IEnumerable<string> SettingKeys()
    {
        var settings = JsonNode.Parse(File.ReadAllText(RepoPaths.Combine("src", "application", "Pragma.Accounts.Application", "appsettings.json")))!.AsObject();
        return Flatten(settings, string.Empty).Where(k => !NotExposedAsEnvironmentVariables.Any(p => k.StartsWith(p, StringComparison.Ordinal))).Distinct();
    }

    private static IEnumerable<string> Flatten(JsonNode node, string prefix)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    foreach (var key in Flatten(child!, prefix.Length == 0 ? name : $"{prefix}__{name}"))
                    {
                        yield return key;
                    }
                }

                break;
            case JsonArray:
                yield return $"{prefix}__0";
                break;
            default:
                yield return prefix;
                break;
        }
    }

    private static HashSet<string> EnvExampleVariables() =>
        File.ReadAllLines(RepoPaths.Combine(".env.example"))
            .Select(line => line.TrimStart('#', ' '))
            .Select(line => EnvVariable().Match(line))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void EveryAppSetting_IsDocumentedInEnvExample()
    {
        var documented = EnvExampleVariables();

        var missing = SettingKeys().Where(k => !documented.Contains(k)).ToList();

        Assert.Empty(missing);
    }

    [Fact]
    public void EveryEnvExampleVariable_IsAnAppSettingOrAKnownPlatformVariable()
    {
        var known = SettingKeys().Concat(ExternalVariables).ToHashSet(StringComparer.Ordinal);

        var unknown = EnvExampleVariables().Where(v => !known.Contains(v)).ToList();

        Assert.Empty(unknown);
    }

    [Fact]
    public void ReadmeEnvironmentVariableTable_ListsEverySetting()
    {
        var readme = File.ReadAllText(RepoPaths.Combine("README.md"));

        var missing = SettingKeys().Concat(ExternalVariables).Where(k => !readme.Contains($"`{k}`", StringComparison.Ordinal)).ToList();

        Assert.Empty(missing);
    }

    [Theory]
    [InlineData("## Descripcion")]
    [InlineData("## Estructura")]
    [InlineData("## Variables de entorno")]
    [InlineData("## Comandos")]
    [InlineData("## Endpoints")]
    [InlineData("## Seguridad")]
    [InlineData("## Notas operativas")]
    [InlineData("## Documentacion")]
    public void Readme_HasTheMandatorySections(string heading) =>
        Assert.Contains(heading, File.ReadAllText(RepoPaths.Combine("README.md")), StringComparison.Ordinal);

    [Theory]
    [InlineData("docs/glosario.md")]
    [InlineData("docs/threat-model.md")]
    [InlineData("docs/asyncapi.yaml")]
    [InlineData("docs/api-compatibility.md")]
    [InlineData("docs/sensitive-data-catalog.md")]
    [InlineData("docs/adr/0001-arquitectura-hexagonal.md")]
    [InlineData("docs/adr/0002-azure-service-bus-y-outbox.md")]
    [InlineData("docs/adr/0003-autenticacion-microsoft-entra-id.md")]
    [InlineData("docs/adr/0004-soft-delete-y-concurrencia-optimista.md")]
    [InlineData("docs/runbooks/dependencia-caida.md")]
    [InlineData("docs/runbooks/dlq-outbox.md")]
    [InlineData("docs/runbooks/rotacion-de-secretos.md")]
    [InlineData("docs/runbooks/rollback.md")]
    [InlineData("docs/runbooks/incidentes.md")]
    [InlineData("tests/load/accounts.js")]
    public void RequiredDocumentationArtifacts_Exist(string relativePath) =>
        Assert.True(File.Exists(RepoPaths.Combine(relativePath.Split('/'))), $"{relativePath} is missing");

    [Fact]
    public void EverySensitiveProperty_IsListedInTheCatalog()
    {
        var catalog = File.ReadAllText(RepoPaths.Combine("docs", "sensitive-data-catalog.md"));
        var sensitive = new[] { typeof(Account).Assembly, typeof(AccountResponse).Assembly }
            .SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetProperties().Select(p => (Type: t, Property: p)))
            .Where(x => x.Property.GetCustomAttributes(typeof(SensitiveAttribute), true).Length > 0)
            .Select(x => $"{x.Type.Name}.{x.Property.Name}")
            .ToList();

        Assert.NotEmpty(sensitive);
        Assert.All(sensitive, entry => Assert.Contains($"`{entry}`", catalog, StringComparison.Ordinal));
    }

    [Fact]
    public void ConventionalCommitScript_AcceptsAndRejectsTheRightMessages()
    {
        var script = RepoPaths.Combine("scripts", "check-conventions.sh");
        Assert.True(File.Exists(script));
        Assert.Equal(0, Run(script, "commit", "feat(accounts): add cursor pagination"));
        Assert.Equal(0, Run(script, "commit", "fix!: drop the legacy endpoint"));
        Assert.NotEqual(0, Run(script, "commit", "added some stuff"));
        Assert.NotEqual(0, Run(script, "commit", "Feat: capitalized type"));
        Assert.Equal(0, Run(script, "branch", "feat/cursor-pagination"));
        Assert.Equal(0, Run(script, "branch", "main"));
        Assert.NotEqual(0, Run(script, "branch", "my-random-branch"));
        Assert.NotEqual(0, Run(script, "branch", "Feat/Upper"));
    }

    private static int Run(string script, string kind, string value)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("bash")
        {
            ArgumentList = { script, kind, value },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        return process.ExitCode;
    }

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9_]*)=")]
    private static partial Regex EnvVariable();
}
