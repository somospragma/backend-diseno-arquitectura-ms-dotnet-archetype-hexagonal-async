using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Infrastructure.Iso20022;

/// <summary>
/// Maps a <see cref="BalanceStatement"/> to an ISO 20022 camt.053.001.xx (BankToCustomerStatement) message and back.
/// One implementation serves every supported version: only the namespace (<see cref="Camt053Schema"/>) changes.
/// Stage 1 of the profile: LINQ to XML over the minimum subset of elements. Stage 2 (types generated from the
/// official XSD) is described in docs/profiles.md.
/// </summary>
internal sealed class Camt053Mapper
{
    public const string ClosingBookedBalance = "CLBD";
    public const string Credit = "CRDT";

    private readonly XNamespace _ns;

    /// <summary>Creates a mapper for one camt.053.001.xx version.</summary>
    public Camt053Mapper(Camt053Schema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        Schema = schema;
        _ns = schema.Namespace;
    }

    /// <summary>The version this mapper reads and writes.</summary>
    public Camt053Schema Schema { get; }

    /// <summary>Builds the camt.053 document. <paramref name="messageId"/> is used as GrpHdr/MsgId and Stmt/Id (Max35Text).</summary>
    public XDocument ToDocument(BalanceStatement statement, string messageId, DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var amount = new XElement(_ns + "Amt", new XAttribute("Ccy", statement.Balance.Currency.Value), statement.Balance.Amount.ToString(CultureInfo.InvariantCulture));
        return new XDocument(
            new XElement(
                _ns + "Document",
                new XElement(
                    _ns + "BkToCstmrStmt",
                    new XElement(
                        _ns + "GrpHdr",
                        new XElement(_ns + "MsgId", messageId),
                        new XElement(_ns + "CreDtTm", createdAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))),
                    new XElement(
                        _ns + "Stmt",
                        new XElement(_ns + "Id", messageId),
                        new XElement(_ns + "Acct", new XElement(_ns + "Id", new XElement(_ns + "IBAN", statement.Account.Value))),
                        new XElement(
                            _ns + "Bal",
                            new XElement(_ns + "Tp", new XElement(_ns + "CdOrPrtry", new XElement(_ns + "Cd", ClosingBookedBalance))),
                            amount,
                            new XElement(_ns + "CdtDbtInd", Credit),
                            new XElement(_ns + "Dt", new XElement(_ns + "Dt", statement.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))))));
    }

    public string ToXml(BalanceStatement statement, string messageId, DateTimeOffset createdAt) =>
        ToDocument(statement, messageId, createdAt).ToString(SaveOptions.DisableFormatting);

    /// <summary>Parses a camt.053 message (DTD processing is prohibited) and extracts the closing booked balance.</summary>
    public BalanceStatement FromXml(string xml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, settings);
            return FromDocument(XDocument.Load(reader));
        }
        catch (XmlException ex)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"The {Schema.MessageName} message is not well-formed XML: {ex.Message}");
        }
    }

    public BalanceStatement FromDocument(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var statement = StatementOf(document);
        var iban = Descend(statement, "Acct", "Id", "IBAN")?.Value;
        var balance = ClosingBalanceOf(statement);
        var amountElement = Descend(balance, "Amt") ?? throw Invalid("The balance has no amount");
        var money = MonetaryAmount.Of(ReadAmount(amountElement), CurrencyCode.Of(amountElement.Attribute("Ccy")?.Value));
        return BalanceStatement.Of(Iban.Of(iban), money, ReadDate(balance));
    }

    private XElement StatementOf(XDocument document)
    {
        var isCamt053 = document.Root is { } root && root.Name == _ns + "Document";
        return (isCamt053 ? Descend(document.Root, "BkToCstmrStmt", "Stmt") : null)
            ?? throw Invalid($"The message is not a {Schema.MessageName} document ({Schema.Namespace})");
    }

    /// <summary>The closing booked balance (CLBD). Only credit balances are supported: the domain balance is never negative.</summary>
    private XElement ClosingBalanceOf(XElement statement)
    {
        var balance = statement.Elements(_ns + "Bal").FirstOrDefault(b => Descend(b, "Tp", "CdOrPrtry", "Cd")?.Value == ClosingBookedBalance)
            ?? throw Invalid("The statement has no closing booked balance (CLBD)");
        return Descend(balance, "CdtDbtInd")?.Value == Credit ? balance : throw Invalid("Only credit balances (CRDT) are supported");
    }

    private static decimal ReadAmount(XElement amount) =>
        decimal.TryParse(amount.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw Invalid("The balance amount is not a decimal number");

    private DateOnly ReadDate(XElement balance) =>
        DateOnly.TryParseExact(Descend(balance, "Dt", "Dt")?.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw Invalid("The balance date is not a valid ISO date");

    /// <summary>Follows a path of child element names. Returns null as soon as one is missing.</summary>
    private XElement? Descend(XElement? start, params string[] names)
    {
        var current = start;
        foreach (var name in names)
        {
            current = current?.Element(_ns + name);
        }

        return current;
    }

    private static BusinessException Invalid(string message) => new(ErrorCatalog.ValidationError, message);
}
