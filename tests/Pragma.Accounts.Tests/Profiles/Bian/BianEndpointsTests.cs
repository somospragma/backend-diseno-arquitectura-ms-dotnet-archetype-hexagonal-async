using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Infrastructure.Api.Bian;
using Pragma.Accounts.Tests.Api;
namespace Pragma.Accounts.Tests.Profiles.Bian;
/// <summary>The four CurrentAccountFacility operations end to end (security, validation and the mapping to the use cases).</summary>
public sealed class BianEndpointsTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private const string Mount = BianCurrentAccountEndpoints.MountPath;
    private const string RawEmail = "ana.perez@example.com";
    private readonly HttpClient _client = factory.CreateOwnerClient();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private static CurrentAccountFacilityDto Facility(string name = "Ana Perez", string type = "PersonalCurrentAccount", string? amount = "100.50", string? status = null) =>
        new(
            new AccountIdentificationDto(null, null, name),
            new ItemInventoryDto(RawEmail),
            new AccountTypeDto(type),
            "USD",
            amount is null ? null : new BalanceDto(amount, null),
            status is null ? null : new AccountStatusDto(status));
    private async Task<string> InitiateAsync()
    {
        var response = await _client.PostAsJsonAsync($"{Mount}/CurrentAccount/Initiate", Facility(), _ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_ct));
        return json.RootElement.GetProperty("CurrentAccountNumber").GetProperty("Account").GetString()!;
    }
    [Fact]
    public async Task Initiate_CreatesTheAccount_ReturnsTheBianRepresentation_AndMasksThePersonalData()
    {
        var response = await _client.PostAsJsonAsync($"{Mount}/CurrentAccount/Initiate", Facility(), _ct);
        var raw = await response.Content.ReadAsStringAsync(_ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Headers.ETag);
        Assert.DoesNotContain(RawEmail, raw, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(raw);
        var root = json.RootElement;
        Assert.Equal("Ana Perez", root.GetProperty("CurrentAccountNumber").GetProperty("Name").GetString());
        Assert.Equal("PersonalCurrentAccount", root.GetProperty("AccountType").GetProperty("Currentaccounttypevalues").GetString());
        Assert.Equal("Enabled", root.GetProperty("AccountStatus").GetProperty("Accountstatustypevalues").GetString());
        Assert.Equal("100.50", root.GetProperty("AccountBalance").GetProperty("AssetHolding").GetString());
        Assert.Equal("CRDT", root.GetProperty("AccountBalance").GetProperty("CreditDebitIndicator").GetString());
        Assert.False(root.TryGetProperty("AccountCurrency", out _));
    }
    [Fact]
    public async Task Retrieve_ReturnsTheAccountInitiated()
    {
        var id = await InitiateAsync();
        var response = await _client.GetAsync($"{Mount}/CurrentAccount/{id}/Retrieve", _ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CurrentAccountFacilityDto>(_ct);
        Assert.Equal(id, body!.CurrentAccountNumber!.Account);
        Assert.Equal("Enabled", body.AccountStatus!.Value);
    }
    [Fact]
    public async Task Update_AppliesOnlyThePresentFields()
    {
        var id = await InitiateAsync();
        var update = new CurrentAccountFacilityDto(new AccountIdentificationDto(null, null, "Ana Maria"), null, null, null, new BalanceDto("250", null), null);
        var response = await _client.PutAsJsonAsync($"{Mount}/CurrentAccount/{id}/Update", update, _ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CurrentAccountFacilityDto>(_ct);
        Assert.Equal("Ana Maria", body!.CurrentAccountNumber!.Name);
        Assert.Equal("250", body.AccountBalance!.AssetHolding);
        Assert.Equal("PersonalCurrentAccount", body.AccountType!.Value);
    }
    [Theory]
    [InlineData("Enabled", "Enabled")]
    [InlineData("Disabled", "Disabled")]
    [InlineData("Pending", "Pending")]
    public async Task Control_ChangesTheStatus(string requested, string expected)
    {
        var id = await InitiateAsync();
        var control = new CurrentAccountFacilityDto(null, null, null, null, null, new AccountStatusDto(requested));
        var response = await _client.PutAsJsonAsync($"{Mount}/CurrentAccount/{id}/Control", control, _ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CurrentAccountFacilityDto>(_ct);
        Assert.Equal(expected, body!.AccountStatus!.Value);
    }
    [Theory]
    [InlineData("Deleted")]
    [InlineData("Proforma")]
    [InlineData("")]
    public async Task Control_WithAnUnsupportedOrMissingStatus_Returns400(string status)
    {
        var id = await InitiateAsync();
        var control = new CurrentAccountFacilityDto(null, null, null, null, null, status.Length == 0 ? null : new AccountStatusDto(status));
        var response = await _client.PutAsJsonAsync($"{Mount}/CurrentAccount/{id}/Control", control, _ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("AccountStatus.Accountstatustypevalues", await response.Content.ReadAsStringAsync(_ct), StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("", "PersonalCurrentAccount", "10", "USD", "CurrentAccountNumber.Name")]
    [InlineData("Ana", "", "10", "USD", "AccountType.Currentaccounttypevalues")]
    [InlineData("Ana", "PersonalCurrentAccount", "abc", "USD", "AccountBalance.AssetHolding")]
    [InlineData("Ana", "PersonalCurrentAccount", "-1", "USD", "AccountBalance.AssetHolding")]
    [InlineData("Ana", "PersonalCurrentAccount", "10", "ZZZ", "AccountCurrency")]
    public async Task Initiate_Invalid_Returns400PointingAtTheBianProperty(string name, string type, string amount, string currency, string expectedField)
    {
        var body = Facility(name, type, amount) with { AccountCurrency = currency };
        var response = await _client.PostAsJsonAsync($"{Mount}/CurrentAccount/Initiate", body, _ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expectedField, await response.Content.ReadAsStringAsync(_ct), StringComparison.Ordinal);
    }
    [Fact]
    public async Task Retrieve_UnknownAccount_Returns404() =>
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"{Mount}/CurrentAccount/unknown/Retrieve", _ct)).StatusCode);
    [Fact]
    public async Task Retrieve_AnotherOwnersAccount_Returns403()
    {
        var id = await InitiateAsync();
        var other = factory.CreateClientFor("owner-0002");
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync($"{Mount}/CurrentAccount/{id}/Retrieve", _ct)).StatusCode);
    }
    [Fact]
    public async Task Anonymous_Returns401()
    {
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{Mount}/CurrentAccount/x/Retrieve", _ct)).StatusCode);
    }
    [Fact]
    public void Mapper_StatusMapping_IsABijectionOnTheSupportedStates()
    {
        foreach (var status in Enum.GetValues<AccountStatus>())
        {
            var bian = BianMapper.ToBianStatus(status);
            Assert.True(BianMapper.TryToStatusCode(bian, out var code));
            Assert.Equal(status.ToCode(), code);
        }
        Assert.False(BianMapper.TryToStatusCode("Deleted", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => BianMapper.ToBianStatus((AccountStatus)99));
    }
}
