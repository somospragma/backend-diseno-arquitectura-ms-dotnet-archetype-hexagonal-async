using System.Reflection;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
namespace Pragma.Accounts.Tests.Profiles;
/// <summary>
/// Architecture rules of the optional profiles (bian, consumer, cosmos, iso20022). The assemblies are discovered by
/// name, so the file keeps compiling when a profile is deleted (docs/profiles.md).
/// </summary>
public sealed class ProfileArchitectureTests
{
    private static readonly string[] EntryPointProfiles = ["Pragma.Accounts.Infrastructure.Api.Bian", "Pragma.Accounts.Infrastructure.Consumer"];
    private static readonly string[] DrivenAdapterProfiles = ["Pragma.Accounts.Infrastructure.Cosmos", "Pragma.Accounts.Infrastructure.Iso20022"];
    private static readonly string[] CoreAdapters =
    [
        "Pragma.Accounts.Infrastructure.Persistence", "Pragma.Accounts.Infrastructure.Cache",
        "Pragma.Accounts.Infrastructure.Messaging", "Pragma.Accounts.Infrastructure.CreditScore",
    ];
    private static readonly string[] Roles = ["Gateway", "Publisher", "Store", "Broker", "UnitOfWork", "Cache", "Repository"];
    private static Assembly? TryLoad(string name)
    {
        try
        {
            return Assembly.Load(name);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
    private static List<Assembly> Present(IEnumerable<string> names) => names.Select(TryLoad).OfType<Assembly>().ToList();
    private static IEnumerable<string> References(Assembly assembly) => assembly.GetReferencedAssemblies().Select(r => r.Name ?? string.Empty);
    [Fact]
    public void TheDomain_NeverReferencesAProfile()
    {
        var profiles = EntryPointProfiles.Concat(DrivenAdapterProfiles).ToList();
        var offending = new[] { typeof(Account).Assembly, typeof(IAccountRepository).Assembly, typeof(CreateAccountUseCase).Assembly }
            .SelectMany(a => References(a).Where(profiles.Contains).Select(r => $"{a.GetName().Name} -> {r}"))
            .ToList();
        Assert.Empty(offending);
    }
    [Fact]
    public void EntryPointProfiles_DoNotReferenceDrivenAdapters()
    {
        var forbidden = CoreAdapters.Concat(DrivenAdapterProfiles).ToList();
        var offending = Present(EntryPointProfiles)
            .SelectMany(a => References(a).Where(forbidden.Contains).Select(r => $"{a.GetName().Name} -> {r}"))
            .ToList();
        Assert.Empty(offending);
    }
    [Fact]
    public void DrivenAdapterProfiles_DoNotReferenceOtherAdaptersOrEntryPoints()
    {
        var offending = new List<string>();
        foreach (var adapter in Present(DrivenAdapterProfiles))
        {
            var forbidden = CoreAdapters.Concat(DrivenAdapterProfiles).Concat(EntryPointProfiles).Append("Pragma.Accounts.Infrastructure.Api");
            offending.AddRange(References(adapter).Where(r => forbidden.Contains(r) && r != adapter.GetName().Name).Select(r => $"{adapter.GetName().Name} -> {r}"));
        }
        Assert.Empty(offending);
    }
    [Fact]
    public void ProfileMappers_AreInternal()
    {
        var offending = Present(EntryPointProfiles.Concat(DrivenAdapterProfiles))
            .SelectMany(a => a.GetTypes())
            .Where(t => t.IsClass && t.Name.EndsWith("Mapper", StringComparison.Ordinal) && t.IsVisible)
            .Select(t => t.FullName)
            .ToList();
        Assert.Empty(offending);
    }
    [Fact]
    public void ProfilePortImplementations_AreInternal_AndNamedAfterTheirRole()
    {
        var ports = typeof(IAccountRepository).Assembly.GetTypes().Where(t => t.IsInterface).ToHashSet();
        var implementations = Present(DrivenAdapterProfiles)
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.GetInterfaces().Any(ports.Contains))
            .ToList();
        Assert.All(implementations, t => Assert.False(t.IsVisible, $"{t.Name} must not be public"));
        Assert.All(implementations, t => Assert.Contains(Roles, role => t.Name.EndsWith(role, StringComparison.Ordinal)));
    }
}
