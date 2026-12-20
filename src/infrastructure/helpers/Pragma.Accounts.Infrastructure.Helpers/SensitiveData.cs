using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Pragma.Accounts.Domain.Model.Sensitive;

namespace Pragma.Accounts.Infrastructure.Helpers;

/// <summary>
/// Enforces the [Sensitive] attribute on JSON output: any string property marked with it is masked by
/// the strategy it declares, so a response cannot leak the value by forgetting to call a masker.
/// </summary>
public static class SensitiveJson
{
    /// <summary>JSON options (web defaults) with the masking modifier. Used to describe objects safely in logs.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = CreateResolver(),
    };

    /// <summary>Resolver with the masking modifier, to plug into HTTP JSON options.</summary>
    public static DefaultJsonTypeInfoResolver CreateResolver()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(Modifier);
        return resolver;
    }

    public static void Modifier(JsonTypeInfo typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (var property in typeInfo.Properties)
        {
            var attribute = property.AttributeProvider?
                .GetCustomAttributes(typeof(SensitiveAttribute), true)
                .OfType<SensitiveAttribute>()
                .FirstOrDefault();
            if (attribute is null || property.PropertyType != typeof(string) || property.Get is not { } getter)
            {
                continue;
            }

            property.Get = instance => DataMasker.Mask(getter(instance) as string, attribute.Strategy);
        }
    }

    /// <summary>JSON text of the object with every [Sensitive] property masked. Safe to put in a log message.</summary>
    public static string Describe(object? value) =>
        value is null ? "null" : SensitiveScrubber.Scrub(JsonSerializer.Serialize(value, value.GetType(), Options));
}

/// <summary>
/// Last line of defense for logs: masks e-mail addresses, bearer/JWT tokens and secrets in connection
/// strings inside any text that is about to be written.
/// </summary>
public static partial class SensitiveScrubber
{
    public const string RedactedToken = "[REDACTED_TOKEN]";

    public static string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = BearerPattern().Replace(text, "Bearer [REDACTED]");
        result = JwtPattern().Replace(result, RedactedToken);
        result = SecretPairPattern().Replace(result, "$1=[REDACTED]");
        return EmailPattern().Replace(result, match => DataMasker.MaskEmail(match.Value));
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]*")]
    private static partial Regex JwtPattern();

    [GeneratedRegex(@"(?i)bearer\s+[A-Za-z0-9._~+/=\-]+")]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?i)\b(password|pwd|sharedaccesskey|accountkey|secret|client_secret)\s*=\s*[^;\s""]+")]
    private static partial Regex SecretPairPattern();
}
