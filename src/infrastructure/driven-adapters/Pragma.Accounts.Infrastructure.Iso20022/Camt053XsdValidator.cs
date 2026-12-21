using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
namespace Pragma.Accounts.Infrastructure.Iso20022;
/// <summary>
/// Validates a camt.053.001.xx message against the official XSD of its version. The XSDs are versioned in contracts/iso20022/
/// with their checksum (contracts/iso20022/SOURCE); a validator is created for one <see cref="Camt053Schema"/>, so a message
/// of another version is rejected (its namespace is not declared in the schema).
/// </summary>
internal sealed class Camt053XsdValidator
{
    private readonly XmlSchemaSet _schemas = new() { XmlResolver = null };
    /// <summary>Loads the XSD of <paramref name="schema"/> from <paramref name="xsdPath"/>.</summary>
    public Camt053XsdValidator(Camt053Schema schema, string xsdPath)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(xsdPath);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(xsdPath, settings);
        _schemas.Add(schema.Namespace, reader);
        _schemas.Compile();
        Schema = schema;
    }
    /// <summary>The version this validator checks.</summary>
    public Camt053Schema Schema { get; }
    /// <summary>Returns the validation errors (empty when the message is valid).</summary>
    public IReadOnlyList<string> Validate(string xml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        var errors = new List<string>();
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var text = new StringReader(xml);
        using var reader = XmlReader.Create(text, settings);
        var document = XDocument.Load(reader);
        // Un documento de otro namespace no es error para XmlSchemaSet (solo un aviso de "sin informacion de schema"):
        // se exige explicitamente el namespace de la version.
        var rootNamespace = document.Root?.Name.NamespaceName;
        if (!string.Equals(rootNamespace, Schema.Namespace, StringComparison.Ordinal))
        {
            errors.Add($"Unexpected namespace '{rootNamespace}': expected '{Schema.Namespace}'");
            return errors;
        }
        document.Validate(_schemas, (_, args) => errors.Add(args.Message));
        return errors;
    }
}
