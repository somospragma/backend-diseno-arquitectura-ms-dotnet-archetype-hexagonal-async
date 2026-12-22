using System.Reflection;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
namespace Pragma.Accounts.Tests.Architecture;
/// <summary>
/// Tactical DDD rules (ARQ-O-017) checked by reflection over the domain assemblies: immutable value objects,
/// aggregate roots without public setters or references to other roots, repositories that only handle roots,
/// independent bounded contexts and inner entities that stay inside their aggregate.
/// </summary>
public sealed class DddArchitectureTests
{
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Assembly ModelAssembly = typeof(Account).Assembly;
    private static readonly Assembly PortsAssembly = typeof(IAccountRepository).Assembly;
    private static readonly Assembly UseCasesAssembly = typeof(CreateAccountUseCase).Assembly;
    private static readonly Assembly[] DomainAssemblies = [ModelAssembly, PortsAssembly, UseCasesAssembly];
    private static readonly HashSet<Type> Wrappers =
    [
        typeof(Task<>), typeof(ValueTask<>), typeof(Page<>), typeof(IReadOnlyList<>), typeof(IReadOnlyCollection<>),
        typeof(IEnumerable<>), typeof(List<>), typeof(Nullable<>), typeof(Versioned<>),
    ];
    private static readonly string[] SharedNamespaces = ["SharedKernel", "Exceptions", "Sensitive"];
    private static bool InheritsGeneric(Type type, Type genericDefinition)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == genericDefinition)
            {
                return true;
            }
        }
        return false;
    }
    private static bool IsRoot(Type type) => InheritsGeneric(type, typeof(AggregateRoot<>));
    private static bool IsInnerEntity(Type type) => InheritsGeneric(type, typeof(Entity<>)) && !IsRoot(type);
    private static List<Type> ModelTypes() =>
        ModelAssembly.GetTypes().Where(t => t.Namespace?.StartsWith("Pragma.Accounts.Domain.Model", StringComparison.Ordinal) == true).ToList();
    /// <summary>Every type a signature mentions, unwrapping generic arguments, arrays and by-ref types.</summary>
    private static IEnumerable<Type> Leaves(Type type)
    {
        if (type.IsByRef || type.IsArray)
        {
            return Leaves(type.GetElementType()!);
        }
        if (type.IsGenericType)
        {
            var arguments = type.GetGenericArguments().SelectMany(Leaves);
            return Wrappers.Contains(type.GetGenericTypeDefinition()) ? arguments : arguments.Prepend(type);
        }
        return [type];
    }
    private static IEnumerable<Type> SignatureTypes(Type type)
    {
        var members = type.GetMembers(AnyInstance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        foreach (var member in members)
        {
            switch (member)
            {
                case FieldInfo field:
                    yield return field.FieldType;
                    break;
                case PropertyInfo property:
                    yield return property.PropertyType;
                    break;
                case MethodBase method:
                    foreach (var parameter in method.GetParameters())
                    {
                        yield return parameter.ParameterType;
                    }
                    if (method is MethodInfo info)
                    {
                        yield return info.ReturnType;
                    }
                    break;
            }
        }
    }
    private static bool IsAllowedInRepository(Type type) =>
        type == typeof(void) || type.IsPrimitive || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTimeOffset)
        || type == typeof(CancellationToken) || type == typeof(Task) || type == typeof(Revision) || IsRoot(type)
        || typeof(IValueObject).IsAssignableFrom(type) || type.Name.EndsWith("Criteria", StringComparison.Ordinal);
    /// <summary>The context of a domain type: the first namespace segment below Model, Ports or UseCases (null for the shared namespaces).</summary>
    private static string? ContextOf(Type type)
    {
        var segments = type.Namespace?.Split('.') ?? [];
        var index = Array.FindIndex(segments, s => s is "Model" or "Ports" or "UseCases");
        var context = index >= 0 && index + 1 < segments.Length ? segments[index + 1] : null;
        return context is null || SharedNamespaces.Contains(context) ? null : context;
    }
    [Fact]
    public void ValueObjects_AreImmutableRecords_WithoutPublicSetters()
    {
        var valueObjects = ModelAssembly.GetTypes().Where(t => t is { IsClass: true } && typeof(IValueObject).IsAssignableFrom(t)).ToList();
        Assert.Contains(typeof(AccountId), valueObjects);
        Assert.Contains(typeof(CurrencyCode), valueObjects);
        Assert.Contains(typeof(Iban), valueObjects);
        var offending = new List<string>();
        foreach (var type in valueObjects)
        {
            if (type.GetMethod("<Clone>$", AnyInstance) is null)
            {
                offending.Add($"{type.Name} is not a record");
            }
            offending.AddRange(type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.SetMethod is { IsPublic: true })
                .Select(p => $"{type.Name}.{p.Name} has a public setter"));
            offending.AddRange(type.GetFields(BindingFlags.Public | BindingFlags.Instance)
                .Where(f => !f.IsInitOnly)
                .Select(f => $"{type.Name}.{f.Name} is a mutable public field"));
        }
        Assert.Empty(offending);
    }
    [Fact]
    public void AggregateRoots_HaveNoPublicSetters_AndReferenceOtherRootsOnlyById()
    {
        var roots = ModelTypes().Where(t => t is { IsClass: true, IsAbstract: false } && IsRoot(t)).ToList();
        Assert.Contains(typeof(Account), roots);
        var offending = new List<string>();
        foreach (var root in roots)
        {
            offending.AddRange(root.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.SetMethod is { IsPublic: true })
                .Select(p => $"{root.Name}.{p.Name} has a public setter"));
            var memberTypes = root.GetFields(AnyInstance | BindingFlags.DeclaredOnly).Select(f => f.FieldType)
                .Concat(root.GetProperties(AnyInstance | BindingFlags.DeclaredOnly).Select(p => p.PropertyType));
            offending.AddRange(memberTypes.SelectMany(Leaves).Where(IsRoot).Select(t => $"{root.Name} holds the aggregate root {t.Name}: reference it by id"));
        }
        Assert.Empty(offending);
    }
    [Fact]
    public void Repositories_OnlyHandleAggregateRoots_NeverInnerEntities()
    {
        var repositories = PortsAssembly.GetTypes().Where(t => t.IsInterface && t.Name.EndsWith("Repository", StringComparison.Ordinal)).ToList();
        Assert.Contains(typeof(IAccountRepository), repositories);
        var offending = new List<string>();
        foreach (var repository in repositories)
        {
            foreach (var type in SignatureTypes(repository).SelectMany(Leaves).Distinct())
            {
                var allowed = IsAllowedInRepository(type);
                if (!allowed || IsInnerEntity(type))
                {
                    offending.Add($"{repository.Name} uses {type.Name}");
                }
            }
        }
        Assert.Empty(offending);
    }
    /// <summary>
    /// The concurrency version belongs to persistence: it travels next to the aggregate (<see cref="Versioned{T}"/>), never inside it.
    /// The version of an event contract (SchemaVersion) is a different thing and is allowed.
    /// </summary>
    [Fact]
    public void DomainModel_HoldsNoConcurrencyVersion()
    {
        var offending = new List<string>();
        foreach (var type in ModelTypes())
        {
            foreach (var member in type.GetMembers(AnyInstance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var names = member is MethodBase method
                    ? method.GetParameters().Select(p => p.Name ?? string.Empty).Prepend(member.Name)
                    : [member.Name];
                offending.AddRange(names.Where(IsConcurrencyName).Select(name => $"{type.Name}.{member.Name}: {name}"));
            }
        }

        Assert.Empty(offending);
    }

    private static bool IsConcurrencyName(string name) =>
        !name.Contains("SchemaVersion", StringComparison.OrdinalIgnoreCase)
        && (name.Contains("Version", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Revision", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ETag", StringComparison.Ordinal));

    /// <summary>Contexts are the first namespace segment below Model, Ports and UseCases. They may only share the shared kernel.</summary>
    [Fact]
    public void BoundedContexts_DoNotDependOnEachOther()
    {
        var all = DomainAssemblies.SelectMany(a => a.GetTypes()).Where(t => t.Namespace is not null).ToList();
        var contexts = all.Select(ContextOf).Where(c => c is not null).Distinct().ToList();
        // One context in the example. With the bian template the context is renamed (CurrentAccount): the rule does not care about the name.
        Assert.NotEmpty(contexts);
        var offending = new List<string>();
        foreach (var type in all)
        {
            var own = ContextOf(type);
            if (own is null)
            {
                continue;
            }
            offending.AddRange(SignatureTypes(type).SelectMany(Leaves).Distinct()
                .Where(used => used.Namespace is not null && DomainAssemblies.Contains(used.Assembly))
                .Where(used => ContextOf(used) is { } other && other != own)
                .Select(used => $"{type.Name} ({own}) depends on {used.Name} ({ContextOf(used)})"));
        }
        Assert.Empty(offending);
    }
    [Fact]
    public void InnerEntities_AreNotUsedOutsideTheirAggregatePackage()
    {
        var inner = ModelTypes().Where(IsInnerEntity).ToList();
        var offending = new List<string>();
        foreach (var entity in inner)
        {
            var aggregateNamespace = entity.Namespace!;
            var users = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.GetName().Name?.StartsWith("Pragma.Accounts.", StringComparison.Ordinal) == true
                    && a.GetName().Name != "Pragma.Accounts.Tests")
                .SelectMany(a => a.GetTypes())
                .Where(t => t != entity && t.Namespace != aggregateNamespace && t.Namespace?.StartsWith(aggregateNamespace + ".", StringComparison.Ordinal) != true);
            offending.AddRange(users.Where(t => SignatureTypes(t).SelectMany(Leaves).Contains(entity)).Select(t => $"{t.FullName} uses {entity.Name}"));
        }
        // The example has no inner entities: the rule is in place for the aggregates added later.
        Assert.Empty(offending);
    }
}
