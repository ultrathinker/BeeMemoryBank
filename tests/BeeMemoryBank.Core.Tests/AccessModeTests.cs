using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BeeMemoryBank.Core.Tests;

/// <summary>Losing a folder rule, whatever takes it away, never shows a person more than before.</summary>
public class AccessModeTests : TestFixture
{
    private UserRepository _users = null!;
    private RoleRepository _roles = null!;
    private RoleAclRepository _roleRules = null!;
    private FolderAclRepository _userRules = null!;
    private FolderAccessService _access = null!;
    private UserService _userService = null!;
    private RoleService _roleService = null!;
    private HardDeleteService _purge = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", "AdminPass1");
        await Session.UnlockAsync("AdminPass1");

        _users = new UserRepository(Factory);
        _roles = new RoleRepository(Factory);
        _roleRules = new RoleAclRepository(Factory);
        _userRules = new FolderAclRepository(Factory);
        _access = NewAccessService(_userRules);
        _userService = new UserService(_users, new KeySlotRepository(Factory), Session, _roles, _access, factory: Factory);
        _roleService = new RoleService(_roles, _roleRules, _users, FolderRepo, _access);
        _purge = new HardDeleteService(Factory, new NullEventLogger(), new LamportClock(), new NodeIdentityRepository(Factory),
            new MediaStorageOptions(Path.Combine(Path.GetTempPath(), "bmb_media_" + Guid.NewGuid().ToString("N"))));
    }

    private FolderAccessService NewAccessService(IFolderAclRepository userRules) => new(new ServiceCollection()
        .AddSingleton<IDbConnectionFactory>(_ => Factory)
        .AddScoped<IFolderAclRepository>(_ => userRules)
        .AddScoped<IRoleRepository>(_ => new RoleRepository(Factory))
        .AddScoped<IRoleAclRepository>(_ => new RoleAclRepository(Factory))
        .AddScoped<IUserRepository>(_ => new UserRepository(Factory))
        .AddScoped(_ => FolderRepo)
        .AddScoped(_ => ScopeHolder)
        .BuildServiceProvider());

    [Fact]
    public async Task PurgingTheOnlyAllowedFolder_ShowsThePersonNothingNew()
    {
        var client = await FolderService.CreateAsync("/ClientX");
        var guest = await PersonAsync("guest");
        await AllowAsync(guest, client.Id);
        (await SeesAsync(guest, "/Other")).Should().BeFalse("one allow rule restricts to its folder");

        var preview = (await _purge.PreviewFolderAsync(client.Id, CancellationToken.None))!;
        await _purge.DeleteFolderAsync(client.Id, preview.Status, preview.Token, 1, null, CancellationToken.None);

        (await SeesAsync(guest, "/Other")).Should().BeFalse("the purge took the rule, not the restriction");
        (await SeesAsync(guest, "/")).Should().BeFalse();
    }

    [Fact]
    public async Task APurgeFromAnotherNode_ShowsThePersonNothingNew()
    {
        var client = await FolderService.CreateAsync("/ClientX");
        var guest = await PersonAsync("guest");
        await AllowAsync(guest, client.Id);

        await _purge.ApplyRemoteAsync(
            new HardDeleteEventPayload("folder", "/ClientX", DateTime.UtcNow, "/ClientX", "A", [client.Id], []),
            long.MaxValue / 2, Guid.NewGuid(), CancellationToken.None);

        (await FolderRepo.GetByPathAsync("/ClientX")).Should().BeNull();
        (await SeesAsync(guest, "/Other")).Should().BeFalse();
    }

    [Fact]
    public async Task RemovingTheLastAllowRuleByHand_LeavesNothingVisible()
    {
        var work = await FolderService.CreateAsync("/Work");
        var guest = await PersonAsync("guest");
        await AllowAsync(guest, work.Id);

        await _userRules.RemoveByUserAndFolderAsync(guest, work.Id);

        (await SeesAsync(guest, "/Other")).Should().BeFalse();
        (await SeesAsync(guest, "/Work")).Should().BeFalse();
    }

    [Fact]
    public async Task RemovingTheLastAllowRuleOfARole_LeavesItsHoldersNothingVisible()
    {
        var work = await FolderService.CreateAsync("/Work");
        var guest = await PersonAsync("guest");
        await _roleService.AddRuleAsync(UserRoles.User, work.Id, AclEffect.Allow, false);

        await _roleService.RemoveRuleAsync(UserRoles.User, work.Id);

        (await SeesAsync(guest, "/Other")).Should().BeFalse();
    }

    [Fact]
    public async Task MovingAPersonOffARoleThatListsFolders_DoesNotOpenTheVault()
    {
        var work = await FolderService.CreateAsync("/Work");
        await _roleService.CreateAsync("contractor", "Contractor", null, RoleBasePolicy.Closed);
        await _roleService.AddRuleAsync("contractor", work.Id, AclEffect.Allow, false);
        var guest = await PersonAsync("guest", "contractor");

        await _userService.UpdateUserAsync(guest, "guest", UserRoles.User);

        (await SeesAsync(guest, "/Other")).Should().BeFalse("choosing another role is not choosing the whole vault");
    }

    [Fact]
    public async Task AnAllowOnADeletedFolder_DoesNotOpenTheFolderMadeAgainAtItsPath()
    {
        var old = await FolderService.CreateAsync("/ClientX");
        var guest = await PersonAsync("guest");
        await AllowAsync(guest, old.Id);
        await FolderService.DeleteAsync(old.Id);

        await FolderService.CreateAsync("/ClientX");

        (await SeesAsync(guest, "/ClientX")).Should().BeFalse("an administrator has not confirmed it for the new folder");
    }

    [Fact]
    public async Task ADeny_StaysWithTheRecreatedFolder_ThroughARename()
    {
        var old = await FolderService.CreateAsync("/HR");
        var person = await PersonAsync("reader");
        await _userRules.AddAsync(Rule(person, old.Id, AclEffect.Deny));
        await FolderService.DeleteAsync(old.Id);
        var again = await FolderService.CreateAsync("/HR");

        await FolderService.RenameAsync(again.Id, "People");

        (await SeesAsync(person, "/People")).Should().BeFalse();
    }

    [Fact]
    public async Task AReadOnlyRule_StaysWithTheRecreatedFolder_ThroughARename()
    {
        var all = await FolderService.CreateAsync("/Shared");
        var old = await FolderService.CreateAsync("/Docs");
        var person = await PersonAsync("reader");
        await AllowAsync(person, all.Id);
        await _userRules.AddAsync(Rule(person, old.Id, AclEffect.Allow, readOnly: true));
        await FolderService.DeleteAsync(old.Id);
        var again = await FolderService.CreateAsync("/Docs");

        await FolderService.RenameAsync(again.Id, "Manuals");

        var (_, _, readOnly) = await ResolveAsync(person);
        FolderAccessService.IsReadOnlyForCaller(readOnly, "/Manuals").Should().BeTrue();
    }

    [Fact]
    public async Task ARuleLoadThatRacesAnInvalidation_IsNotKept()
    {
        var hr = await FolderService.CreateAsync("/HR");
        var person = await PersonAsync("reader");
        var racing = new RacingRules(_userRules);
        var access = NewAccessService(racing);
        racing.WhileLoading = async () =>
        {
            await _userRules.AddAsync(Rule(person, hr.Id, AclEffect.Deny));
            access.InvalidateCache(person);
        };

        await access.GetFullAccessInfoAsync(person);
        var (deny, allow, _) = await access.GetFullAccessInfoAsync(person);

        FolderAccessService.IsAccessDenied(deny, allow, "/HR").Should().BeTrue("the rules that were being loaded are out of date");
    }

    [Fact]
    public void DifferentListsOfPaths_HaveDifferentScopeFingerprints()
    {
        static string Of(params string[] deny) =>
            new HttpCallerScope(false, deny.ToHashSet(StringComparer.Ordinal), []).ReadScopeFingerprint;

        Of("/a;d:/b").Should().NotBe(Of("/a", "/b"));
    }

    [Fact]
    public async Task AnAccountWhoseCreatorSaidNothing_SeesNothing_UntilARuleSaysSo()
    {
        var work = await FolderService.CreateAsync("/Work");
        var guest = (await _userService.CreateUserAsync("guest", "guest", "Password1", UserRoles.User)).Id;
        (await SeesAsync(guest, "/Work")).Should().BeFalse();

        await AllowAsync(guest, work.Id);

        (await SeesAsync(guest, "/Work")).Should().BeTrue();
        (await SeesAsync(guest, "/Other")).Should().BeFalse();
    }

    [Fact]
    public async Task OnlyTheExplicitChoice_OpensTheWholeVault_AndItRemovesTheAllowRules()
    {
        var work = await FolderService.CreateAsync("/Work");
        var hr = await FolderService.CreateAsync("/HR");
        var guest = await PersonAsync("guest");
        await AllowAsync(guest, work.Id);
        await _userRules.AddAsync(Rule(guest, hr.Id, AclEffect.Deny));

        await _userRules.SetAccessModeAsync(guest, AccessModes.All);

        (await SeesAsync(guest, "/Other")).Should().BeTrue();
        (await SeesAsync(guest, "/HR")).Should().BeFalse("deny rules stay");
        (await _userRules.GetByUserIdAsync(guest)).Should().ContainSingle(r => r.Effect == AclEffect.Deny);
    }

    [Fact]
    public async Task AnUpdateOfAnAccountReadBeforeItWasRestricted_DoesNotOpenItAgain()
    {
        var work = await FolderService.CreateAsync("/Work");
        var guest = await PersonAsync("guest");
        var readBefore = (await _users.GetByIdAsync(guest))!;
        await AllowAsync(guest, work.Id);

        await _users.UpdateAsync(readBefore);
        await _userRules.RemoveByUserAndFolderAsync(guest, work.Id);

        (await SeesAsync(guest, "/Other")).Should().BeFalse();
    }

    [Fact]
    public async Task ADeletedRole_TakesNothingFromAnybodyIntoTheOpen()
    {
        var work = await FolderService.CreateAsync("/Work");
        await _roleService.CreateAsync("contractor", "Contractor", null, RoleBasePolicy.Closed);
        await _roleService.AddRuleAsync("contractor", work.Id, AclEffect.Allow, false);
        var guest = await PersonAsync("guest", "contractor");
        await _userService.UpdateUserAsync(guest, "guest", UserRoles.User);

        await _roleService.DeleteAsync("contractor");

        (await SeesAsync(guest, "/Other")).Should().BeFalse();
    }

    [Fact]
    public async Task APurgedReadOnlyRule_GrantsNothingOnTheLiveFolderOfThatPath()
    {
        var old = await FolderService.CreateAsync("/Docs");
        var guest = (await _userService.CreateUserAsync("guest", "guest", "Password1", UserRoles.User)).Id;
        await _userRules.AddAsync(Rule(guest, old.Id, AclEffect.Allow, readOnly: true));
        await FolderService.DeleteAsync(old.Id);
        await FolderService.CreateAsync("/Docs");

        var preview = (await _purge.PreviewFolderAsync(old.Id, CancellationToken.None))!;
        await _purge.DeleteFolderAsync(old.Id, preview.Status, preview.Token, 1, null, CancellationToken.None);

        (await SeesAsync(guest, "/Docs")).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADemotion_SaysTheModeOutright(bool openRole)
    {
        var work = await FolderService.CreateAsync("/Work");
        var carol = (await _userService.CreateUserAsync("carol", "carol", "Password1", UserRoles.Superadmin)).Id;

        await _userService.DemoteSuperadminAsync(carol, UserRoles.User,
            openRole ? null : [new DemotionFolderRule(work.Id, AclEffect.Allow)], allowOpenRole: openRole);

        (await SeesAsync(carol, "/Other")).Should().Be(openRole);
        if (!openRole)
        {
            await _userRules.RemoveByUserAndFolderAsync(carol, work.Id);
            (await SeesAsync(carol, "/Work")).Should().BeFalse("the folders were the whole of the choice");
        }
    }

    // ── a folder made again at a path that had rules ────────────────────────────

    /// <summary>A person limited to /Team, with a deny and a read-only allow on /Team/Docs, which is then deleted and made again.</summary>
    private async Task<(int Person, Guid OldDocs, Guid NewDocs)> DocsMadeAgainAsync()
    {
        var team = await FolderService.CreateAsync("/Team");
        var old = await FolderService.CreateAsync("/Team/Docs");
        var person = await PersonAsync("guest");
        await AllowAsync(person, team.Id);
        await _userRules.AddAsync(Rule(person, old.Id, AclEffect.Deny));
        await _userRules.AddAsync(Rule(person, old.Id, AclEffect.Allow, readOnly: true));
        await FolderService.DeleteAsync(old.Id);
        var again = await FolderService.CreateAsync("/Team/Docs");
        return (person, old.Id, again.Id);
    }

    [Fact]
    public async Task RemovingTheRuleOfTheDeletedFolder_LeavesTheDenyOfTheNewOne()
    {
        var (person, oldDocs, newDocs) = await DocsMadeAgainAsync();
        (await SeesAsync(person, "/Team/Docs")).Should().BeFalse();

        // What the bin of every row that is not the live folder's sends: the rows of the deleted folder and the ones kept by path.
        await _userRules.RemoveByUserAndFolderAsync(person, oldDocs);
        foreach (var id in (await _userRules.GetByUserIdAsync(person)).Where(r => r.KeptPath is not null).Select(r => r.FolderId).Distinct().ToList())
            await _userRules.RemoveByUserAndFolderAsync(person, id);

        (await SeesAsync(person, "/Team/Docs")).Should().BeFalse("the deny of the folder that is there was not removed");
        (await _userRules.GetByUserIdAsync(person)).Should().Contain(r => r.FolderId == newDocs && r.Effect == AclEffect.Deny);
    }

    [Fact]
    public async Task EveryKeptRule_IsOfTheFolderItWasOn_NotOfTheNewOne()
    {
        var (person, _, newDocs) = await DocsMadeAgainAsync();

        (await _userRules.GetByUserIdAsync(person)).Where(r => r.KeptPath is not null).Should().NotContain(r => r.FolderId == newDocs);
    }

    [Fact]
    public async Task RemovingTheRuleOfTheFolderThatIsThere_LiftsWhatTheDeletedOneLeft()
    {
        var (person, _, newDocs) = await DocsMadeAgainAsync();

        await _userRules.RemoveByUserAndFolderAsync(person, newDocs);

        (await SeesAsync(person, "/Team/Docs")).Should().BeTrue("the administrator removed the rule of this path");
        var (_, _, readOnly) = await ResolveAsync(person);
        FolderAccessService.IsReadOnlyForCaller(readOnly, "/Team/Docs").Should().BeFalse();
    }

    [Fact]
    public async Task RemovingTheRoleRuleOfTheDeletedFolder_LeavesTheDenyOfTheNewOne()
    {
        var old = await FolderService.CreateAsync("/Docs");
        await _roleService.CreateAsync("editors", "Editors", null, RoleBasePolicy.Open);
        await _roleService.AddRuleAsync("editors", old.Id, AclEffect.Deny, isReadOnly: false);
        var person = await PersonAsync("guest", "editors");
        await FolderService.DeleteAsync(old.Id);
        var again = await FolderService.CreateAsync("/Docs");

        await _roleService.RemoveRuleAsync("editors", old.Id);
        foreach (var id in (await _roleRules.GetByRoleNameAsync("editors")).Where(r => r.KeptPath is not null).Select(r => r.FolderId).Distinct().ToList())
            await _roleService.RemoveRuleAsync("editors", id);

        (await SeesAsync(person, "/Docs")).Should().BeFalse("the deny of the folder that is there was not removed");
        (await _roleRules.GetByRoleNameAsync("editors")).Should().Contain(r => r.FolderId == again.Id && r.Effect == AclEffect.Deny);
    }

    [Fact]
    public async Task ARoleAllow_CanBeConfirmedForTheFolderMadeAgain()
    {
        var old = await FolderService.CreateAsync("/Docs");
        await _roleService.CreateAsync("editors", "Editors", null, RoleBasePolicy.Closed);
        await _roleService.AddRuleAsync("editors", old.Id, AclEffect.Allow, isReadOnly: true);
        var person = await PersonAsync("guest", "editors");
        await FolderService.DeleteAsync(old.Id);
        var again = await FolderService.CreateAsync("/Docs");

        await _roleService.AddRuleAsync("editors", again.Id, AclEffect.Allow, isReadOnly: true);

        (await SeesAsync(person, "/Docs")).Should().BeTrue();
    }

    [Fact]
    public async Task SwitchingReadOnly_OnARuleKeptByPath_LeavesItAsItIs()
    {
        var old = await FolderService.CreateAsync("/Docs");
        var person = await PersonAsync("guest");
        await _userRules.AddAsync(Rule(person, old.Id, AclEffect.Allow, readOnly: true));
        var preview = (await _purge.PreviewFolderAsync(old.Id, CancellationToken.None))!;
        await _purge.DeleteFolderAsync(old.Id, preview.Status, preview.Token, 1, null, CancellationToken.None);

        await _userRules.SetReadOnlyAsync(person, old.Id, AclEffect.Allow, false);

        (await _userRules.GetByUserIdAsync(person)).Should().ContainSingle().Which.IsReadOnly.Should().BeTrue("a kept rule is only a restriction");
    }

    // ── the cache of rules follows the folder ───────────────────────────────────

    [Fact]
    public async Task DeletingAFolder_IsSeenAtOnce()
    {
        var client = await FolderService.CreateAsync("/ClientX");
        var guest = await PersonAsync("guest");
        await AllowAsync(guest, client.Id);
        _access.InvalidateCache(guest);
        (await _access.GetFullAccessInfoAsync(guest)).allowPaths.Should().Contain("/ClientX");

        await FolderService.DeleteAsync(client.Id);

        var (deny, allow, _) = await _access.GetFullAccessInfoAsync(guest);
        FolderAccessService.IsAccessDenied(deny, allow, "/ClientX").Should().BeTrue();
    }

    [Fact]
    public async Task AFolderThatComesBack_IsSeenAtOnce()
    {
        var work = await FolderService.CreateAsync("/Work");
        var guest = await PersonAsync("guest");
        await AllowAsync(guest, work.Id);
        await FolderService.DeleteAsync(work.Id);
        _access.InvalidateCache(guest);
        (await _access.GetFullAccessInfoAsync(guest)).allowPaths.Should().BeEmpty();

        // What a newer folder_create from another node does to a deleted row of the same id.
        var row = (await FolderRepo.GetByIdAsync(work.Id, includeDeleted: true))!;
        row.Status = "A";
        row.DeletedAt = null;
        await FolderRepo.UpdateAsync(row);

        (await _access.GetFullAccessInfoAsync(guest)).allowPaths.Should().Contain("/Work");
    }

    [Fact]
    public async Task ADeleteThatArrivesFromAnotherNode_IsSeenAtOnce()
    {
        var client = await FolderService.CreateAsync("/ClientX");
        var guest = await PersonAsync("guest");
        await AllowAsync(guest, client.Id);
        _access.InvalidateCache(guest);
        (await _access.GetFullAccessInfoAsync(guest)).allowPaths.Should().Contain("/ClientX");

        // The single-folder delete an incoming event makes: no service, only the repository.
        await FolderRepo.SoftDeleteAsync(client.Id, DateTime.UtcNow);

        (await _access.GetFullAccessInfoAsync(guest)).allowPaths.Should().BeEmpty();
    }

    [Fact]
    public async Task ARenamedFolder_IsSeenAtOnce()
    {
        var before = await FolderService.CreateAsync("/Payroll");
        var guest = await PersonAsync("guest");
        await _userRules.AddAsync(Rule(guest, before.Id, AclEffect.Deny));
        _access.InvalidateCache(guest);
        (await SeesAsync(guest, "/Payroll")).Should().BeFalse();
        (await _access.GetFullAccessInfoAsync(guest)).denyPaths.Should().Contain("/Payroll");

        await FolderRepo.RenamePathAsync("/Payroll", "/Salaries", before.Id, lamportTs: 9, Guid.NewGuid(), DateTime.UtcNow);

        (await _access.GetFullAccessInfoAsync(guest)).denyPaths.Should().Contain("/Salaries");
    }

    // ── a role never opens while it lists folders ───────────────────────────────

    [Fact]
    public async Task ARoleDeletedWhileItWasBeingSaved_IsReportedAsGone()
    {
        await _roleService.CreateAsync("contractor", "Contractor", null, RoleBasePolicy.Closed);
        var racing = new RacingRoleRules(_roleRules) { AfterReading = () => _roles.DeleteAsync("contractor") };
        var service = new RoleService(_roles, racing, _users, FolderRepo, _access);

        var save = async () => await service.UpdateAsync("contractor", "Contractor", null, RoleBasePolicy.Open);

        await save.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task ARoleThatGotAnAllow_WhileItWasBeingOpened_StaysListed()
    {
        var work = await FolderService.CreateAsync("/Work");
        await _roleService.CreateAsync("contractor", "Contractor", null, RoleBasePolicy.Closed);
        var racing = new RacingRoleRules(_roleRules);
        var service = new RoleService(_roles, racing, _users, FolderRepo, _access);
        racing.AfterReading = () => _roleService.AddRuleAsync("contractor", work.Id, AclEffect.Allow, false);

        var open = async () => await service.UpdateAsync("contractor", "Contractor", null, RoleBasePolicy.Open);

        await open.Should().ThrowAsync<InvalidOperationException>();
        (await _roles.GetByNameAsync("contractor"))!.AccessMode.Should().Be(AccessModes.Listed);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    /// <summary>Answers with what it read, then lets a change happen: the check of a caller is overtaken.</summary>
    private sealed class RacingRoleRules(IRoleAclRepository inner) : IRoleAclRepository
    {
        public Func<Task>? AfterReading { get; set; }

        public async Task<List<RoleAclEntry>> GetByRoleNameAsync(string roleName)
        {
            var rows = await inner.GetByRoleNameAsync(roleName);
            if (AfterReading is { } act)
            {
                AfterReading = null;
                await act();
            }
            return rows;
        }

        public Task AddAsync(RoleAclEntry entry) => inner.AddAsync(entry);
        public Task SetReadOnlyAsync(string roleName, Guid folderId, AclEffect effect, bool isReadOnly) => inner.SetReadOnlyAsync(roleName, folderId, effect, isReadOnly);
        public Task RemoveByRoleAndFolderAsync(string roleName, Guid folderId) => inner.RemoveByRoleAndFolderAsync(roleName, folderId);
        public Task<List<string>> GetRoleNamesByFolderIdAsync(Guid folderId) => inner.GetRoleNamesByFolderIdAsync(folderId);
        public Task<Dictionary<string, int>> CountEntriesPerRoleAsync() => inner.CountEntriesPerRoleAsync();
        public Task<List<FolderAclMarkRow>> ListMarkRowsAsync() => inner.ListMarkRowsAsync();
        public Task SetAccessModeAsync(string roleName, string accessMode) => inner.SetAccessModeAsync(roleName, accessMode);
    }


    /// <summary>A person on <paramref name="role"/> opened to the whole vault: what an account without rules was before the upgrade.</summary>
    private async Task<int> PersonAsync(string name, string role = UserRoles.User) =>
        (await _userService.CreateUserAsync(name, name, "Password1", role, accessMode: AccessModes.All)).Id;

    private static FolderAclEntry Rule(int userId, Guid folderId, AclEffect effect, bool readOnly = false) => new()
    {
        UserId = userId, FolderId = folderId, Effect = effect, IsReadOnly = readOnly, CreatedAt = DateTime.UtcNow,
    };

    private Task AllowAsync(int userId, Guid folderId) => _userRules.AddAsync(Rule(userId, folderId, AclEffect.Allow));

    private async Task<(HashSet<string> Deny, HashSet<string> Allow, HashSet<string> ReadOnly)> ResolveAsync(int userId)
    {
        _access.InvalidateCache(userId);
        return await _access.GetFullAccessInfoAsync(userId);
    }

    private async Task<bool> SeesAsync(int userId, string path)
    {
        var (deny, allow, _) = await ResolveAsync(userId);
        return !FolderAccessService.IsAccessDenied(deny, allow, path);
    }

    /// <summary>Answers with what it read before <see cref="WhileLoading"/> ran, as a load that a change overtakes does.</summary>
    private sealed class RacingRules(IFolderAclRepository inner) : IFolderAclRepository
    {
        public Func<Task>? WhileLoading { get; set; }

        public async Task<List<FolderAclEntry>> GetByUserIdAsync(int userId)
        {
            var rows = await inner.GetByUserIdAsync(userId);
            if (WhileLoading is { } act)
            {
                WhileLoading = null;
                await act();
            }
            return rows;
        }

        public Task AddAsync(FolderAclEntry entry) => inner.AddAsync(entry);
        public Task RemoveByUserAndFolderAsync(int userId, Guid folderId) => inner.RemoveByUserAndFolderAsync(userId, folderId);
        public Task<List<int>> GetUserIdsByFolderIdAsync(Guid folderId) => inner.GetUserIdsByFolderIdAsync(folderId);
        public Task SetReadOnlyAsync(int userId, Guid folderId, AclEffect effect, bool isReadOnly) => inner.SetReadOnlyAsync(userId, folderId, effect, isReadOnly);
        public Task<List<FolderAclMarkRow>> ListMarkRowsAsync() => inner.ListMarkRowsAsync();
        public Task SetAccessModeAsync(int userId, string accessMode) => inner.SetAccessModeAsync(userId, accessMode);
    }
}
