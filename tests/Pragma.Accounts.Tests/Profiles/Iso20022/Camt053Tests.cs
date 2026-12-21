using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FsCheck.Xunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Iso20022;
using Pragma.Accounts.Tests.Properties;
using Pragma.Accounts.Tests.TestSupport;
namespace Pragma.Accounts.Tests.Profiles.Iso20022;
/// <summary>
/// ISO 20022 camt.053 profile: mapping, round trip, gateway, version configuration and validation against the official XSDs
/// of camt.053.001.13 (default) and camt.053.001.08 (CBPR+ clients).
/// </summary>
public sealed class Camt053Tests
{
    private const string XsdMissing = "XSD oficial no presente: ver contracts/iso20022/README.md";
    private static readonly DateTimeOffset Created = new(2026, 3, 1, 9, 15, 30, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private static readonly string[] BothVersions = ["13", "08"];
    public static TheoryData<string> Versions() => new() { "13", "08" };
    private static Camt053Mapper MapperOf(string version) => new(Camt053Schema.Of(version));
    private static XNamespace NamespaceOf(string version) => Camt053Schema.Of(version).Namespace;
    private static BalanceStatement Statement(string amount = "1234.56", string currency = "EUR") =>
        BalanceStatement.Of(
            Iban.Of("DE89370400440532013000"),
            MonetaryAmount.Of(decimal.Parse(amount, CultureInfo.InvariantCulture), CurrencyCode.Of(currency)),
            new DateOnly(2026, 2, 28));
    private static string XsdPath(string version) => RepoPaths.Combine(Camt053Schema.Of(version).XsdRelativePath.Split('/'));
    private static Camt053XsdValidator ValidatorOf(string version)
    {
        var path = XsdPath(version);
        Assert.SkipUnless(File.Exists(path), XsdMissing);
        return new Camt053XsdValidator(Camt053Schema.Of(version), path);
    }
    private static ServiceProvider ProviderWith(TimeProvider clock, string? version = null)
    {
        var values = new Dictionary<string, string?>();
        if (version is not null)
        {
            values["Iso20022:Camt053Version"] = version;
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddIso20022BalanceStatements(configuration);
        return services.BuildServiceProvider();
    }
    [Fact]
    public void Schema_DefaultsToV13AndExposesTheNamespaceAndXsdOfEachVersion()
    {
        Assert.Equal("13", Camt053Schema.DefaultVersion);
        Assert.Same(Camt053Schema.V13, Camt053Schema.Of("13"));
        Assert.Same(Camt053Schema.V08, Camt053Schema.Of("08"));
        Assert.Equal("urn:iso:std:iso:20022:tech:xsd:camt.053.001.13", Camt053Schema.V13.Namespace);
        Assert.Equal("urn:iso:std:iso:20022:tech:xsd:camt.053.001.08", Camt053Schema.V08.Namespace);
        Assert.Equal("contracts/iso20022/camt.053.001.13.xsd", Camt053Schema.V13.XsdRelativePath);
        Assert.Equal("camt.053.001.08.xsd", Camt053Schema.V08.XsdFileName);
    }
    [Theory]
    [InlineData("14")]
    [InlineData("8")]
    [InlineData("")]
    [InlineData(null)]
    public void Schema_RejectsAnUnsupportedVersion(string? version) =>
        Assert.Throws<ArgumentException>(() => Camt053Schema.Of(version));
    [Theory]
    [MemberData(nameof(Versions))]
    public void ToDocument_WritesTheMandatoryElementsOfTheSubset(string version)
    {
        var ns = NamespaceOf(version);
        var document = MapperOf(version).ToDocument(Statement(), "MSG0001", Created);
        var root = document.Root!;
        var statement = root.Element(ns + "BkToCstmrStmt")!.Element(ns + "Stmt")!;
        var balance = statement.Element(ns + "Bal")!;
        Assert.Equal(ns + "Document", root.Name);
        Assert.Equal("MSG0001", root.Element(ns + "BkToCstmrStmt")!.Element(ns + "GrpHdr")!.Element(ns + "MsgId")!.Value);
        Assert.Equal("2026-03-01T09:15:30Z", root.Element(ns + "BkToCstmrStmt")!.Element(ns + "GrpHdr")!.Element(ns + "CreDtTm")!.Value);
        Assert.Equal("MSG0001", statement.Element(ns + "Id")!.Value);
        Assert.Equal("DE89370400440532013000", statement.Element(ns + "Acct")!.Element(ns + "Id")!.Element(ns + "IBAN")!.Value);
        Assert.Equal("CLBD", balance.Element(ns + "Tp")!.Element(ns + "CdOrPrtry")!.Element(ns + "Cd")!.Value);
        Assert.Equal("EUR", balance.Element(ns + "Amt")!.Attribute("Ccy")!.Value);
        Assert.Equal("1234.56", balance.Element(ns + "Amt")!.Value);
        Assert.Equal("CRDT", balance.Element(ns + "CdtDbtInd")!.Value);
        Assert.Equal("2026-02-28", balance.Element(ns + "Dt")!.Element(ns + "Dt")!.Value);
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public void ToXml_RoundTripsThroughFromXml(string version)
    {
        var mapper = MapperOf(version);
        var statement = Statement("0.05", "USD");
        Assert.Equal(statement, mapper.FromXml(mapper.ToXml(statement, "MSG0002", Created)));
    }
    [Property]
    public bool RoundTrip_EveryValidStatementSurvivesToXmlAndBackInBothVersions(uint country, ulong bban, byte currencyIndex, uint units, ushort days)
    {
        var currency = DomainPropertyTests.CurrencyAt(currencyIndex);
        var statement = BalanceStatement.Of(
            DomainPropertyTests.IbanFrom(country, bban),
            MonetaryAmount.Of(units / DomainPropertyTests.Pow10(currency.MinorUnits), currency),
            new DateOnly(2000, 1, 1).AddDays(days));
        return BothVersions.All(version =>
        {
            var mapper = MapperOf(version);
            return mapper.FromXml(mapper.ToXml(statement, "MSG", Created)) == statement;
        });
    }
    public static TheoryData<string, string, string> InvalidMessages() => new()
    {
        { "13", "not xml at all", "well-formed" },
        { "13", "<Document xmlns=\"urn:other\"/>", "camt.053.001.13" },
        { "08", "<Document xmlns=\"urn:other\"/>", "camt.053.001.08" },
        { "13", "<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY x \"y\">]><Document/>", "well-formed" },
    };
    [Theory]
    [MemberData(nameof(InvalidMessages))]
    public void FromXml_RejectsMessagesThatAreNotCamt053OfTheConfiguredVersion(string version, string xml, string expectedMessagePart)
    {
        var ex = Assert.Throws<BusinessException>(() => MapperOf(version).FromXml(xml));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
        Assert.Contains(expectedMessagePart, ex.Message, StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("13", "08")]
    [InlineData("08", "13")]
    public void FromXml_RejectsAMessageOfTheOtherVersion(string mapperVersion, string messageVersion)
    {
        var xml = MapperOf(messageVersion).ToXml(Statement(), "MSG0004", Created);
        var ex = Assert.Throws<BusinessException>(() => MapperOf(mapperVersion).FromXml(xml));
        Assert.Contains($"camt.053.001.{mapperVersion}", ex.Message, StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("CLBD", "DBIT", "Only credit")]
    [InlineData("OPBD", "CRDT", "closing booked")]
    public void FromXml_RejectsUnsupportedBalances(string code, string indicator, string expectedMessagePart)
    {
        var mapper = MapperOf("13");
        var xml = mapper.ToXml(Statement(), "M", Created).Replace("CLBD", code, StringComparison.Ordinal).Replace("CRDT", indicator, StringComparison.Ordinal);
        var ex = Assert.Throws<BusinessException>(() => mapper.FromXml(xml));
        Assert.Contains(expectedMessagePart, ex.Message, StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("1234.56", "abc", "decimal")]
    [InlineData("2026-02-28", "28/02/2026", "ISO date")]
    public void FromXml_RejectsMalformedValues(string original, string replacement, string expectedMessagePart)
    {
        var mapper = MapperOf("08");
        var xml = mapper.ToXml(Statement(), "M", Created).Replace(original, replacement, StringComparison.Ordinal);
        var ex = Assert.Throws<BusinessException>(() => mapper.FromXml(xml));
        Assert.Contains(expectedMessagePart, ex.Message, StringComparison.Ordinal);
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public void FromXml_RejectsMissingAmountIbanAndCurrency(string version)
    {
        var mapper = MapperOf(version);
        var ns = NamespaceOf(version);
        var noAmount = XDocument.Parse(mapper.ToXml(Statement(), "M", Created));
        noAmount.Descendants(ns + "Amt").Remove();
        Assert.Throws<BusinessException>(() => mapper.FromDocument(noAmount));
        var noIban = XDocument.Parse(mapper.ToXml(Statement(), "M", Created));
        noIban.Descendants(ns + "IBAN").Remove();
        Assert.Throws<BusinessException>(() => mapper.FromDocument(noIban));
        var noCurrency = XDocument.Parse(mapper.ToXml(Statement(), "M", Created));
        noCurrency.Descendants(ns + "Amt").Single().Attribute("Ccy")!.Remove();
        Assert.Throws<BusinessException>(() => mapper.FromDocument(noCurrency));
        var unknownCurrency = XDocument.Parse(mapper.ToXml(Statement(), "M", Created));
        unknownCurrency.Descendants(ns + "Amt").Single().SetAttributeValue("Ccy", "ZZZ");
        Assert.Throws<BusinessException>(() => mapper.FromDocument(unknownCurrency));
    }
    [Fact]
    public void Mapper_RejectsNullArguments()
    {
        var mapper = MapperOf("13");
        Assert.Throws<ArgumentNullException>(() => { _ = new Camt053Mapper(null!); });
        Assert.Throws<ArgumentNullException>(() => mapper.ToDocument(null!, "M", Created));
        Assert.Throws<ArgumentException>(() => mapper.ToDocument(Statement(), " ", Created));
        Assert.Throws<ArgumentNullException>(() => mapper.FromDocument(null!));
        Assert.Throws<ArgumentException>(() => mapper.FromXml(" "));
    }
    [Fact]
    public async Task Gateway_EmitsAV13MessageByDefaultStampedWithTheClock()
    {
        var clock = new FakeTimeProvider(Created);
        using var provider = ProviderWith(clock);
        var gateway = provider.GetRequiredService<IBalanceStatementGateway>();
        var xml = await gateway.EmitAsync(Statement(), _ct);
        var ns = NamespaceOf("13");
        var document = XDocument.Parse(xml);
        Assert.Equal(ns + "Document", document.Root!.Name);
        Assert.Equal(32, document.Descendants(ns + "MsgId").Single().Value.Length);
        Assert.Equal("2026-03-01T09:15:30Z", document.Descendants(ns + "CreDtTm").Single().Value);
        Assert.Equal(Statement(), MapperOf("13").FromXml(xml));
        await Assert.ThrowsAsync<ArgumentNullException>(() => gateway.EmitAsync(null!, _ct));
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public async Task Gateway_EmitsTheVersionConfiguredInIso20022Camt053Version(string version)
    {
        using var provider = ProviderWith(new FakeTimeProvider(Created), version);
        var xml = await provider.GetRequiredService<IBalanceStatementGateway>().EmitAsync(Statement(), _ct);
        Assert.Equal(NamespaceOf(version) + "Document", XDocument.Parse(xml).Root!.Name);
        Assert.Equal(Statement(), MapperOf(version).FromXml(xml));
    }
    [Theory]
    [InlineData("14")]
    [InlineData("8")]
    [InlineData("013")]
    [InlineData("abc")]
    public void Registration_FailsWhenTheConfiguredVersionIsInvalid(string version)
    {
        using var provider = ProviderWith(new FakeTimeProvider(Created), version);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<Iso20022Options>>().Value);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IBalanceStatementGateway>());
    }
    [Fact]
    public void Registration_ProvidesTheGatewayWithoutAnExplicitClock()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddIso20022BalanceStatements(configuration).BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IBalanceStatementGateway>());
        Assert.Equal("13", provider.GetRequiredService<IOptions<Iso20022Options>>().Value.Camt053Version);
        Assert.Throws<ArgumentNullException>(() => Iso20022ServiceCollectionExtensions.AddIso20022BalanceStatements(null!, configuration));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddIso20022BalanceStatements(null!));
    }
    [Fact]
    public void XsdValidator_RejectsNullAndBlankArguments()
    {
        Assert.Throws<ArgumentNullException>(() => { _ = new Camt053XsdValidator(null!, "x.xsd"); });
        Assert.Throws<ArgumentException>(() => { _ = new Camt053XsdValidator(Camt053Schema.V13, " "); });
        var validator = ValidatorOf("13");
        Assert.Throws<ArgumentException>(() => validator.Validate(" "));
    }
    /// <summary>FIN-O-010: the generated message is valid against the official XSD of its version. Skipped (never passed) only if the XSD file is missing.</summary>
    [Theory]
    [MemberData(nameof(Versions))]
    public void GeneratedMessage_IsValidAgainstTheOfficialXsd(string version)
    {
        var validator = ValidatorOf(version);
        Assert.Equal(version, validator.Schema.Version);
        Assert.Empty(validator.Validate(MapperOf(version).ToXml(Statement(), "MSG0003", Created)));
        Assert.Empty(validator.Validate(MapperOf(version).ToXml(Statement("500", "JPY"), "MSG0005", Created)));
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public void XsdValidator_RejectsAMessageWithoutMsgId(string version)
    {
        var document = XDocument.Parse(MapperOf(version).ToXml(Statement(), "MSG0006", Created));
        document.Descendants(NamespaceOf(version) + "MsgId").Remove();
        Assert.NotEmpty(ValidatorOf(version).Validate(document.ToString()));
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public void XsdValidator_RejectsAnInvalidCurrencyCode(string version)
    {
        var document = XDocument.Parse(MapperOf(version).ToXml(Statement(), "MSG0007", Created));
        document.Descendants(NamespaceOf(version) + "Amt").Single().SetAttributeValue("Ccy", "eur");
        Assert.NotEmpty(ValidatorOf(version).Validate(document.ToString()));
    }
    [Theory]
    [InlineData("13", "08")]
    [InlineData("08", "13")]
    public void XsdValidator_RejectsAMessageOfTheOtherVersion(string validatorVersion, string messageVersion)
    {
        var validator = ValidatorOf(validatorVersion);
        Assert.NotEmpty(validator.Validate(MapperOf(messageVersion).ToXml(Statement(), "MSG0008", Created)));
    }
    [Fact]
    public void OfficialXsds_MatchTheChecksumsPinnedInSource()
    {
        var source = File.ReadAllText(RepoPaths.Combine("contracts", "iso20022", "SOURCE"));
        var entries = Regex.Matches(source, @"local:\s*(\S+)\s+sha256:\s*([0-9a-f]{64})");
        Assert.Equal(2, entries.Count);
        Assert.Equal(
            new[] { Camt053Schema.V08.XsdFileName, Camt053Schema.V13.XsdFileName },
            entries.Select(e => e.Groups[1].Value).Order(StringComparer.Ordinal));
        foreach (Match entry in entries)
        {
            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(RepoPaths.Combine("contracts", "iso20022", entry.Groups[1].Value))));
            Assert.Equal(entry.Groups[2].Value, actual);
        }
        Assert.Contains("ISO 20022 Message Definitions", source, StringComparison.Ordinal);
    }
}
