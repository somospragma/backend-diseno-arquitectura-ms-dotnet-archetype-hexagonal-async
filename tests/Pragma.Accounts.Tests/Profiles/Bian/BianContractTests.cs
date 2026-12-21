using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Infrastructure.Api.Bian;
using Pragma.Accounts.Tests.Api;
using Pragma.Accounts.Tests.TestSupport;
namespace Pragma.Accounts.Tests.Profiles.Bian;
/// <summary>
/// Contract tests of the BIAN v14 profile (FIN-O-002, FIN-O-003, FIN-O-005): the pinned official files are intact,
/// the exposed routes are exactly the CurrentAccountFacility operations of the official OpenAPI, the DTOs only use
/// property names of the official schemas and the events map to channels of the official AsyncAPI.
/// </summary>
public sealed class BianContractTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private static readonly string OpenApiPath = RepoPaths.Combine("contracts", "bian", "CurrentAccount.yaml");
    private static readonly string AsyncApiPath = RepoPaths.Combine("contracts", "bian", "asyncapi", "CurrentAccount.yaml");
    private static readonly string[] Verbs = ["get", "put", "post", "delete", "patch"];
    private static Dictionary<string, object?> OpenApi() => YamlTree.Load(File.ReadAllText(OpenApiPath));
    /// <summary>Every (METHOD, path, operationId) of the official OpenAPI.</summary>
    private static List<(string Method, string Path, string OperationId)> OfficialOperations()
    {
        var paths = YamlTree.Map(OpenApi(), "paths");
        var operations = new List<(string, string, string)>();
        foreach (var (path, item) in paths)
        {
            foreach (var method in Verbs.Where(m => ((Dictionary<string, object?>)item!).ContainsKey(m)))
            {
                var operation = YamlTree.Map(item, method);
                operations.Add((method.ToUpperInvariant(), path, (string)operation["operationId"]!));
            }
        }
        return operations;
    }
    [Fact]
    public void PinnedContracts_MatchTheChecksumsOfTheSourceFile()
    {
        var source = File.ReadAllText(RepoPaths.Combine("contracts", "bian", "SOURCE"));
        var entries = System.Text.RegularExpressions.Regex.Matches(source, @"local:\s*(\S+)\s+sha256:\s*([0-9a-f]{64})");
        Assert.Equal(2, entries.Count);
        foreach (System.Text.RegularExpressions.Match entry in entries)
        {
            var file = RepoPaths.Combine(["contracts", "bian", .. entry.Groups[1].Value.Split('/')]);
            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            Assert.Equal(entry.Groups[2].Value, actual);
        }
        Assert.Contains("d8f05a0ed600c6574f3d3bcaba031997900c03d8", source, StringComparison.Ordinal);
    }
    [Fact]
    public void ExposedRoutes_AreExactlyTheCurrentAccountFacilityOperationsOfTheOfficialContract()
    {
        var exposed = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith(BianCurrentAccountEndpoints.MountPath + "/", StringComparison.Ordinal) == true)
            .Select(e => (
                Method: e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single(),
                Path: e.RoutePattern.RawText![BianCurrentAccountEndpoints.MountPath.Length..],
                OperationId: e.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName))
            .OrderBy(e => e.OperationId, StringComparer.Ordinal)
            .ToList();
        var official = OfficialOperations();
        var expected = official.Where(o => o.OperationId.StartsWith("CurrentAccountFacility/", StringComparison.Ordinal))
            .OrderBy(o => o.OperationId, StringComparer.Ordinal)
            .Select(o => (o.Method, o.Path, o.OperationId))
            .ToList();
        Assert.Equal(4, expected.Count);
        Assert.Equal(expected, exposed);
        Assert.All(exposed, e => Assert.Contains(e, official));
    }
    [Fact]
    public void Dtos_OnlyUsePropertyNamesOfTheOfficialSchemas()
    {
        var schemas = YamlTree.Map(OpenApi(), "components", "schemas");
        var mapping = new (Type Dto, string[] Schemas)[]
        {
            (typeof(CurrentAccountFacilityDto),
                ["InitiateCurrentAccountFacility", "UpdateCurrentAccountFacility", "ControlCurrentAccountFacility", "RetrieveCurrentAccountFacility"]),
            (typeof(AccountIdentificationDto), ["AccountIdentification"]),
            (typeof(ItemInventoryDto), ["ItemInventory"]),
            (typeof(AccountTypeDto), ["Currentaccounttypevalues"]),
            (typeof(AccountStatusDto), ["Accountstatustypevalues"]),
            (typeof(BalanceDto), ["Balance"]),
        };
        foreach (var (dto, schemaNames) in mapping)
        {
            var names = dto.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.DeclaringType == dto)
                .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name)
                .ToList();
            Assert.NotEmpty(names);
            foreach (var schema in schemaNames)
            {
                var official = YamlTree.Map(schemas[schema], "properties").Keys.ToHashSet(StringComparer.Ordinal);
                Assert.All(names, name => Assert.True(official.Contains(name), $"{dto.Name}.{name} is not a property of the official schema {schema}"));
            }
        }
    }
    [Theory]
    [InlineData(AccountEventTypes.Created, "CurrentAccountFacility/Created")]
    [InlineData(AccountEventTypes.Updated, "CurrentAccountFacility/Updated")]
    [InlineData(AccountEventTypes.Deleted, "CurrentAccountFacility/Updated")]
    public void EventMapping_UsesChannelsThatExistInTheOfficialAsyncApi(string eventType, string expectedChannel)
    {
        var channels = YamlTree.Map(YamlTree.Load(File.ReadAllText(AsyncApiPath)), "channels");
        var channel = BianEventMapper.ChannelFor(eventType);
        Assert.Equal(expectedChannel, channel);
        Assert.True(channels.ContainsKey(channel), $"{channel} is not a channel of the official AsyncAPI");
        Assert.Equal(channel, (string)YamlTree.Map(channels, channel)["address"]!);
    }
    [Fact]
    public void EventMapping_RejectsUnknownEventTypes() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BianEventMapper.ChannelFor("OTHER"));
    [Fact]
    public void BianRoutes_AreNotPartOfTheRestOpenApiDocument()
    {
        var openApi = File.ReadAllText(RepoPaths.Combine("docs", "openapi", "openapi.v1.json"));
        Assert.DoesNotContain("/bian/", openApi, StringComparison.Ordinal);
    }
    [Fact]
    public void ProfileDocumentation_Exists() =>
        Assert.All(new[] { "docs/bian.md", "docs/profiles.md", "scripts/bian-fetch.sh" }, path =>
            Assert.True(File.Exists(RepoPaths.Combine(path.Split('/'))), $"{path} is missing"));
}
