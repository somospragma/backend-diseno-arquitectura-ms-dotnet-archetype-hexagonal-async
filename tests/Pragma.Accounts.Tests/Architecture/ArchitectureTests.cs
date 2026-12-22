using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using Pragma.Accounts.Application;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Api;
using Pragma.Accounts.Infrastructure.Cache;
using Pragma.Accounts.Infrastructure.CreditScore;
using Pragma.Accounts.Infrastructure.Helpers;
using Pragma.Accounts.Infrastructure.Messaging;
using Pragma.Accounts.Infrastructure.Persistence;
using static ArchUnitNET.Fluent.ArchRuleDefinition;
using Assembly = System.Reflection.Assembly;

namespace Pragma.Accounts.Tests.Architecture;

/// <summary>Hexagonal architecture, dependency direction and naming-by-role rules (ArchUnitNET, the .NET counterpart of ArchUnit).</summary>
public sealed class ArchitectureTests
{
    private static readonly Assembly ModelAssembly = typeof(Account).Assembly;
    private static readonly Assembly PortsAssembly = typeof(IAccountRepository).Assembly;
    private static readonly Assembly UseCasesAssembly = typeof(CreateAccountUseCase).Assembly;
    private static readonly Assembly[] DrivenAdapters =
    [
        typeof(PersistenceServiceCollectionExtensions).Assembly,
        typeof(CacheOptions).Assembly,
        typeof(ServiceBusOptions).Assembly,
        typeof(CreditScoreOptions).Assembly,
    ];

    private static readonly Assembly EntryPointAssembly = typeof(AccountEndpoints).Assembly;
    private static readonly Assembly HelpersAssembly = typeof(DataMasker).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(ServiceRegistration).Assembly;

    private static readonly ArchUnitNET.Domain.Architecture Arch = new ArchLoader()
        .LoadAssemblies([ModelAssembly, PortsAssembly, UseCasesAssembly, EntryPointAssembly, HelpersAssembly, ApplicationAssembly, .. DrivenAdapters])
        .Build();

    private static readonly IObjectProvider<IType> Domain =
        Types().That().ResideInAssembly(ModelAssembly, PortsAssembly, UseCasesAssembly).As("Domain");

    private static readonly IObjectProvider<IType> Infrastructure =
        Types().That().ResideInAssembly(EntryPointAssembly, [HelpersAssembly, .. DrivenAdapters]).As("Infrastructure");

    // ---- Dependency direction -------------------------------------------------------------------

    [Fact]
    public void Domain_DoesNotDependOnInfrastructure() =>
        AssertRule(Types().That().Are(Domain).Should().NotDependOnAny(Infrastructure));

    [Fact]
    public void Model_DoesNotDependOnPortsOrUseCases() =>
        AssertRule(Types().That().ResideInAssembly(ModelAssembly).Should()
            .NotDependOnAny(Types().That().ResideInAssembly(PortsAssembly, UseCasesAssembly)));

    [Fact]
    public void EntryPoint_DoesNotDependOnDrivenAdapters() =>
        AssertRule(Types().That().ResideInAssembly(EntryPointAssembly).Should()
            .NotDependOnAny(Types().That().ResideInAssembly(DrivenAdapters[0], DrivenAdapters[1..])));

    [Fact]
    public void DrivenAdapters_DoNotDependOnEachOther()
    {
        foreach (var adapter in DrivenAdapters)
        {
            var others = DrivenAdapters.Where(a => a != adapter).ToArray();
            AssertRule(Types().That().ResideInAssembly(adapter).Should()
                .NotDependOnAny(Types().That().ResideInAssembly(others[0], others[1..])));
        }
    }

    /// <summary>A use case never calls another use case: none receives one as a dependency (composition goes through ports or domain services).</summary>
    [Fact]
    public void UseCases_NeverCallOtherUseCases()
    {
        var useCases = UseCasesAssembly.GetTypes().Where(t => t.Name.EndsWith("UseCase", StringComparison.Ordinal)).ToList();
        var offending = useCases
            .SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => (t, p.ParameterType)))
            .Where(pair => useCases.Contains(pair.ParameterType))
            .Select(pair => $"{pair.t.Name} depends on {pair.ParameterType.Name}")
            .ToList();

        Assert.NotEmpty(useCases);
        Assert.Empty(offending);
    }

    /// <summary>The domain references no frameworks: only the BCL.</summary>
    [Fact]
    public void Domain_ReferencesOnlyBaseClassLibraryAndItself()
    {
        string[] allowed = ["System", "Microsoft.Win32", "netstandard", "Pragma.Accounts.Domain"];
        var offending = new[] { ModelAssembly, PortsAssembly, UseCasesAssembly }
            .SelectMany(a => a.GetReferencedAssemblies().Select(r => $"{a.GetName().Name} -> {r.Name}"))
            .Where(r => !allowed.Any(prefix => r.Split(" -> ")[1].StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();

        Assert.Empty(offending);
    }

    // ---- Naming by role -------------------------------------------------------------------------

    /// <summary>The only two non-interfaces of the ports: what a repository returns and the revision it issues.</summary>
    private static readonly System.Type[] PortContracts = [typeof(Versioned<>), typeof(Revision)];

    [Fact]
    public void Ports_AreInterfaces_WithIPrefix()
    {
        AssertRule(Types().That().ResideInAssembly(PortsAssembly)
            .And().DoNotHaveFullName(PortContracts[0].FullName!).And().DoNotHaveFullName(PortContracts[1].FullName!)
            .Should().Be(Interfaces()));
        AssertRule(Interfaces().That().ResideInAssembly(PortsAssembly).Should().HaveNameStartingWith("I"));
    }

    [Fact]
    public void Ports_AreNamedAfterTheirRole()
    {
        string[] roles = ["Gateway", "Publisher", "Store", "Broker", "UnitOfWork", "Repository"];
        // Only types of the Ports namespace: the coverage instrumentation injects its own tracker type into the assembly.
        var offending = PortsAssembly.GetTypes()
            .Where(t => t.Namespace == "Pragma.Accounts.Domain.Ports.Accounts")
            .Where(t => !PortContracts.Contains(t) && !roles.Any(role => t.Name.EndsWith(role, StringComparison.Ordinal)))
            .Select(t => t.Name)
            .ToList();

        Assert.Empty(offending);
    }

    [Fact]
    public void UseCases_AreSealed_AndNamedUseCase() =>
        AssertRule(Classes().That().ResideInAssembly(UseCasesAssembly).And().HaveNameEndingWith("UseCase").Should().BeSealed());

    [Fact]
    public void PublicClassesOfTheUseCaseAssembly_AreUseCasesOrStaticHelpers()
    {
        var offending = UseCasesAssembly.GetExportedTypes()
            .Where(t => t is { IsClass: true } && !(t.IsAbstract && t.IsSealed) && !t.Name.EndsWith("UseCase", StringComparison.Ordinal))
            .Select(t => t.Name)
            .ToList();

        Assert.Empty(offending);
    }

    [Fact]
    public void Mappers_AreInternalToTheirAdapter() =>
        AssertRule(Classes().That().HaveNameEndingWith("Mapper").Should().NotBePublic());

    [Fact]
    public void PortImplementations_AreInternal_AndNamedAfterTheirRole()
    {
        string[] roles = ["Gateway", "Publisher", "Store", "Broker", "UnitOfWork", "Cache", "Repository"];
        var ports = PortsAssembly.GetTypes().ToHashSet();
        var implementations = DrivenAdapters
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.GetInterfaces().Any(ports.Contains))
            .ToList();

        Assert.NotEmpty(implementations);
        Assert.All(implementations, t => Assert.False(t.IsPublic, $"{t.Name} must not be public"));
        Assert.All(implementations, t => Assert.Contains(roles, role => t.Name.EndsWith(role, StringComparison.Ordinal)));
    }

    [Fact]
    public void ExceptionHandlers_AreNamedHandler()
    {
        var handlers = EntryPointAssembly.GetTypes()
            .Where(t => t.GetInterfaces().Any(i => i.Name == "IExceptionHandler" || i.Name == "IEndpointFilter"))
            .ToList();

        Assert.NotEmpty(handlers);
        Assert.All(handlers, t => Assert.True(
            t.Name.EndsWith("Handler", StringComparison.Ordinal) || t.Name.EndsWith("Filter", StringComparison.Ordinal),
            $"{t.Name} must end with Handler or Filter"));
    }

    [Fact]
    public void Options_AreNamedOptionsOrSettings()
    {
        var offending = DrivenAdapters.Append(EntryPointAssembly).Append(ApplicationAssembly)
            .SelectMany(a => a.GetExportedTypes())
            .Where(t => t.GetFields().Any(f => f is { IsLiteral: true, Name: "Section" }))
            .Where(t => !t.Name.EndsWith("Options", StringComparison.Ordinal) && !t.Name.EndsWith("Settings", StringComparison.Ordinal))
            .Select(t => t.Name)
            .ToList();

        Assert.Empty(offending);
    }

    private static void AssertRule(IArchRule rule)
    {
        var violations = rule.Evaluate(Arch).Where(r => !r.Passed).Select(r => r.Description).ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }
}
