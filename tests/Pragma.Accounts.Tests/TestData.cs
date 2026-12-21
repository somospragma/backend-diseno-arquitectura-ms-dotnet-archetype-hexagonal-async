using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Tests;

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);

    public const string OwnerId = "owner-0001";
    public const string OtherOwnerId = "owner-0002";
    public const string AdminId = "admin-0001";

    public static Caller Owner { get; } = new(OwnerId, false);

    public static Caller Other { get; } = new(OtherOwnerId, false);

    public static Caller Admin { get; } = new(AdminId, true);

    public static NewAccount NewAccount(string holder = "Ana Perez") => new(holder, "ana.perez@example.com", "SAVINGS", 100m);

    /// <summary>A stored account owned by <see cref="OwnerId"/> at version 1.</summary>
    public static Account Account(
        string id = "acc-1", AccountStatus status = AccountStatus.Active, string ownerId = OwnerId, long version = 1, string holder = "Ana Perez") =>
        global::Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Account.Restore(
            id, holder, "ana.perez@example.com", "SAVINGS", 100m, status.ToCode(), Now, ownerId, null, version);
}
