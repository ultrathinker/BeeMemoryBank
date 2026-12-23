using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Core.Tests;

/// <summary>
/// Covers the key-slot side of user management. A superadmin's key slot wraps the vault's
/// master DEK with a KEK derived from their plaintext password, so every path that hands a
/// user the superadmin role has to answer the question "where does the plaintext come from?".
/// </summary>
public class UserServiceTests : TestFixture
{
    private UserService Users = null!;
    private UserRepository UserRepo = null!;
    private KeySlotRepository KeySlots = null!;
    private RoleRepository Roles = null!;
    private FolderAccessService FolderAccess = null!;
    private AgentRepository AgentRepo = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", "AdminPass1");
        await Session.UnlockAsync("AdminPass1");

        UserRepo = new UserRepository(Factory);
        KeySlots = new KeySlotRepository(Factory);
        Roles = new RoleRepository(Factory);
        FolderAccess = new FolderAccessService(new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<Core.Interfaces.IDbConnectionFactory>(_ => Factory)
            .AddScoped<Core.Interfaces.IUserRepository>(_ => UserRepo)
            .AddScoped<Core.Interfaces.IRoleRepository>(_ => Roles)
            .AddScoped<Core.Interfaces.IRoleAclRepository>(_ => new RoleAclRepository(Factory))
            .AddScoped<Core.Interfaces.IFolderAclRepository>(_ => new FolderAclRepository(Factory))
            .AddScoped<Core.Interfaces.IFolderRepository>(_ => new FolderRepository(Factory, ScopeHolder))
            .AddScoped(_ => ScopeHolder)
            .BuildServiceProvider());
        AgentRepo = new AgentRepository(Factory);
        Users = new UserService(UserRepo, KeySlots, Session, Roles, FolderAccess, agentRepo: AgentRepo, factory: Factory);
    }

    private async Task<User> CreateRegularUserAsync(string username = "bob", string password = "BobPass1")
        => await Users.CreateUserAsync(username, username, password, UserRoles.User, accessMode: AccessModes.All);

    /// <summary>
    /// Creates an agent owned by <paramref name="ownerId"/> with a real wrapped DEK, the same
    /// shape AgentEndpoints/AgentCommand produce for a superadmin owner. Requires the session to
    /// already be unlocked (it is, throughout this fixture, once InitService has run).
    /// </summary>
    private async Task<int> CreateWrappedAgentAsync(int ownerId, string nameSuffix = "agent")
    {
        var apiKey = AgentKeyHelper.GenerateApiKey();
        var masterDek = Session.GetMasterDek();
        try
        {
            var (ciphertext, iv, salt) = AgentKeyHelper.EncryptDekV1(apiKey, masterDek);
            return await AgentRepo.CreateAsync(new Agent
            {
                Name = "test-" + nameSuffix,
                KeyPrefix = AgentKeyHelper.GetKeyPrefix(apiKey),
                KeyHash = AgentKeyHelper.ComputeKeyHash(apiKey),
                EncryptedDek = ciphertext,
                DekIV = iv,
                Salt = salt,
                KdfVersion = 1,
                Status = "A",
                CreatedAt = DateTime.UtcNow,
                OwnerUserId = ownerId
            });
        }
        finally
        {
            Array.Clear(masterDek);
        }
    }

    [Fact]
    public async Task Promote_WithoutPassword_Succeeds_AndDefersKeySlot()
    {
        var bob = await CreateRegularUserAsync();

        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        var updated = await UserRepo.GetByIdAsync(bob.Id);
        updated!.Role.Should().Be(UserRoles.Superadmin);
        updated.KeySlotId.Should().BeNull("the promoting admin never had Bob's plaintext password");
    }

    [Fact]
    public async Task Promote_LeavesLoginPasswordUntouched()
    {
        var bob = await CreateRegularUserAsync();

        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        (await Users.AuthenticateAsync("bob", "BobPass1")).Should().NotBeNull();
    }

    [Fact]
    public async Task ProvisionMissingKeySlot_AtLogin_CreatesUnlockableSlot()
    {
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        // What the login endpoint does once the password is in hand.
        var authenticated = await Users.AuthenticateAsync("bob", "BobPass1");
        var provisioned = await Users.ProvisionMissingKeySlotAsync(authenticated!, "BobPass1");

        provisioned.Should().BeTrue();
        (await UserRepo.GetByIdAsync(bob.Id))!.KeySlotId.Should().NotBeNull();

        Session.Lock();
        (await Session.UnlockAsync("BobPass1")).Should().BeTrue("Bob's own password now unwraps the DEK");
    }

    [Fact]
    public async Task ProvisionMissingKeySlot_IsIdempotent()
    {
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        var user = (await UserRepo.GetByIdAsync(bob.Id))!;
        (await Users.ProvisionMissingKeySlotAsync(user, "BobPass1")).Should().BeTrue();
        var slotsAfterFirst = (await KeySlots.GetAllAsync()).Count;

        (await Users.ProvisionMissingKeySlotAsync(user, "BobPass1")).Should().BeFalse();
        (await KeySlots.GetAllAsync()).Should().HaveCount(slotsAfterFirst);
    }

    [Fact]
    public async Task ProvisionMissingKeySlot_SkipsNonSuperadmin()
    {
        var bob = await CreateRegularUserAsync();

        (await Users.ProvisionMissingKeySlotAsync(bob, "BobPass1")).Should().BeFalse();
        (await KeySlots.GetAllAsync()).Should().HaveCount(1, "only the admin's slot exists");
    }

    [Fact]
    public async Task ProvisionMissingKeySlot_WhileLocked_IsSkipped_NotFatal()
    {
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);
        var user = (await UserRepo.GetByIdAsync(bob.Id))!;

        Session.Lock();

        (await Users.ProvisionMissingKeySlotAsync(user, "BobPass1")).Should().BeFalse();
        (await UserRepo.GetByIdAsync(bob.Id))!.KeySlotId.Should().BeNull();
    }

    [Fact]
    public async Task Promote_WithPassword_CreatesSlotImmediately_AndResetsLoginPassword()
    {
        var bob = await CreateRegularUserAsync();

        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin, "NewPass1");

        var updated = await UserRepo.GetByIdAsync(bob.Id);
        updated!.KeySlotId.Should().NotBeNull();

        // Slot password and login password are the same secret — they must not drift apart.
        (await Users.AuthenticateAsync("bob", "NewPass1")).Should().NotBeNull();
        (await Users.AuthenticateAsync("bob", "BobPass1")).Should().BeNull();

        Session.Lock();
        (await Session.UnlockAsync("NewPass1")).Should().BeTrue();
    }

    [Fact]
    public async Task AdminChangePassword_ProvisionsMissingSlotForSuperadmin()
    {
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        await Users.AdminChangePasswordAsync(bob.Id, "ResetPass1");

        (await UserRepo.GetByIdAsync(bob.Id))!.KeySlotId.Should().NotBeNull();
        Session.Lock();
        (await Session.UnlockAsync("ResetPass1")).Should().BeTrue();
    }

    [Fact]
    public async Task AdminChangePassword_RewrapsAnExistingSlot_AndRetiresTheOldOne()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        var oldSlotId = carol.KeySlotId!.Value;
        var slotCount = (await KeySlots.GetAllAsync()).Count;

        await Users.AdminChangePasswordAsync(carol.Id, "ResetPass1");

        var stored = (await UserRepo.GetByIdAsync(carol.Id))!;
        stored.KeySlotId.Should().NotBe(oldSlotId);
        (await KeySlots.GetAllAsync()).Should().HaveCount(slotCount, "the old slot must be retired, not kept alongside");

        Session.Lock();
        (await Session.UnlockAsync("CarolPass1")).Should().BeFalse("the old password must stop unwrapping the DEK");
        (await Session.UnlockAsync("ResetPass1")).Should().BeTrue();
    }

    [Fact]
    public async Task ChangePassword_RewrapsAnExistingSlot_AndRetiresTheOldOne()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        var oldSlotId = carol.KeySlotId!.Value;
        var slotCount = (await KeySlots.GetAllAsync()).Count;

        await Users.ChangePasswordAsync(carol.Id, "CarolPass1", "SelfPass1");

        (await UserRepo.GetByIdAsync(carol.Id))!.KeySlotId.Should().NotBe(oldSlotId);
        (await KeySlots.GetAllAsync()).Should().HaveCount(slotCount);

        Session.Lock();
        (await Session.UnlockAsync("CarolPass1")).Should().BeFalse();
        (await Session.UnlockAsync("SelfPass1")).Should().BeTrue();
    }

    [Fact]
    public async Task AdminChangePassword_DoesNotGiveRegularUserASlot()
    {
        var bob = await CreateRegularUserAsync();

        await Users.AdminChangePasswordAsync(bob.Id, "ResetPass1");

        (await UserRepo.GetByIdAsync(bob.Id))!.KeySlotId.Should().BeNull();
        (await KeySlots.GetAllAsync()).Should().HaveCount(1);
    }

    // ---- H6: agent wrapped-DEK lifecycle on promotion/demotion --------------------------------

    /// <summary>What tbl_agent says about one agent, the revoked ones included (AgentRepository.GetByIdAsync answers for active rows only).</summary>
    private async Task<(string Status, bool HasWrappedDek)> AgentRowAsync(int agentId)
    {
        using var conn = Factory.CreateConnection();
        var row = await Dapper.SqlMapper.QuerySingleAsync<(string Status, int Wrapped)>(conn,
            "SELECT status AS Status, CASE WHEN encrypted_dek IS NULL AND dek_iv IS NULL AND salt IS NULL THEN 0 ELSE 1 END AS Wrapped FROM tbl_agent WHERE id = @agentId", new { agentId });
        return (row.Status, row.Wrapped == 1);
    }

    [Fact]
    public async Task Demote_RevokesTheDemotedUsersAgents_AndWipesTheirWrappedDek()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        var agentId = await CreateWrappedAgentAsync(carol.Id);
        (await AgentRepo.GetByIdAsync(agentId))!.CanAutoUnlock.Should().BeTrue("sanity check on the fixture");

        await Users.DemoteSuperadminAsync(carol.Id, UserRoles.User, allowOpenRole: true);

        (await AgentRowAsync(agentId)).Should().Be(("D", false), "a demoted user must not keep an agent: revoked, and no wrapped key left to unlock the vault with");
        (await AgentRepo.GetByIdAsync(agentId)).Should().BeNull("a revoked agent no longer authenticates");
    }

    [Fact]
    public async Task DeleteUser_RevokesTheDeletedUsersAgents_AndWipesTheirWrappedDek()
    {
        // Deleting a user leaves their agent rows behind (owner_user_id is ON DELETE RESTRICT, and the delete only flips is_active), so without an explicit
        // revocation the account is gone while its agent keys stay vault keys - the same hole demotion closes, reached through a different door.
        await Users.CreateUserAsync("keeper", "Keeper", "KeeperPass1", UserRoles.Superadmin);
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        var agentId = await CreateWrappedAgentAsync(carol.Id);
        (await AgentRepo.GetByIdAsync(agentId))!.CanAutoUnlock.Should().BeTrue("sanity check on the fixture");

        await Users.DeleteUserAsync(carol.Id);

        (await AgentRowAsync(agentId)).Should().Be(("D", false), "a deleted user's agents are revoked and no longer unwrap the master DEK");
    }

    [Fact]
    public async Task DeleteUser_ThatFailsTheLastSuperadminGuard_LeavesAgentDeksUntouched()
    {
        // The wipe is irreversible (the plaintext API key is not recoverable from key_hash), so
        // it must sit behind every guard that can still abort the deletion.
        var solo = (await UserRepo.ListActiveAsync()).Single(u => u.Role == UserRoles.Superadmin);
        var agentId = await CreateWrappedAgentAsync(solo.Id);

        var act = async () => await Users.DeleteUserAsync(solo.Id);
        await act.Should().ThrowAsync<InvalidOperationException>();

        (await AgentRepo.GetByIdAsync(agentId))!.CanAutoUnlock.Should().BeTrue(
            "a deletion that was refused must not have already destroyed key material");
    }

    [Fact]
    public async Task Demote_DoesNotTouchAnotherUsersAgents()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        var dave = await Users.CreateUserAsync("dave", "Dave", "DavePass1", UserRoles.Superadmin);
        var daveAgentId = await CreateWrappedAgentAsync(dave.Id);

        await Users.DemoteSuperadminAsync(carol.Id, UserRoles.User, allowOpenRole: true);

        (await AgentRepo.GetByIdAsync(daveAgentId))!.CanAutoUnlock.Should().BeTrue(
            "demoting Carol must never reach Dave's agents");
    }

    [Fact]
    public async Task Demote_ClearingAgentDeks_DoesNotPreventTheRoleChangeItself()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        await CreateWrappedAgentAsync(carol.Id);

        await Users.DemoteSuperadminAsync(carol.Id, UserRoles.User, allowOpenRole: true);

        (await UserRepo.GetByIdAsync(carol.Id))!.Role.Should().Be(UserRoles.User);
    }

    [Fact]
    public async Task Demote_ThatFailsTheLastKeySlotGuard_LeavesAgentDeksUntouched()
    {
        // Promote Bob (his slot stays unprovisioned) so admin still looks demotable on the
        // "last superadmin" count, but admin's key slot remains the only one that can actually
        // unlock the vault -- EnsureAnotherSuperadminHoldsAKeySlotAsync must still refuse this.
        // If agent-DEK stripping ran before that guard, a rejected demotion would irreversibly
        // wipe key material anyway (see the ordering comment in UserService.UpdateUserAsync).
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        var admin = (await UserRepo.GetByUsernameAsync("admin"))!;
        var agentId = await CreateWrappedAgentAsync(admin.Id);

        var act = async () => await Users.DemoteSuperadminAsync(admin.Id, UserRoles.User, allowOpenRole: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*only remaining way to unlock*");
        (await AgentRepo.GetByIdAsync(agentId))!.CanAutoUnlock.Should().BeTrue(
            "a demotion that ultimately failed must not have already wiped irreplaceable key material");
        (await UserRepo.GetByIdAsync(admin.Id))!.Role.Should().Be(UserRoles.Superadmin);
    }

    [Fact]
    public async Task Promote_DoesNotWrapAnExistingAgentsKey()
    {
        // A regular user's agent has no wrapped DEK. Promoting its owner to superadmin cannot
        // retroactively wrap it -- that would need the agent's plaintext API key, which was only
        // ever shown once at creation and is not recoverable from key_hash. Only a NEW agent,
        // created after the promotion, gets wrapped.
        var bob = await CreateRegularUserAsync();
        var agent = new Agent
        {
            Name = "bob-pre-promotion-agent",
            KeyPrefix = "bee_preprom01",
            KeyHash = "hash-preprom",
            Status = "A",
            CreatedAt = DateTime.UtcNow,
            OwnerUserId = bob.Id
        };
        var agentId = await AgentRepo.CreateAsync(agent);
        (await AgentRepo.GetByIdAsync(agentId))!.CanAutoUnlock.Should().BeFalse("sanity check on the fixture");

        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        (await AgentRepo.GetByIdAsync(agentId))!.CanAutoUnlock.Should().BeFalse(
            "promotion must not silently upgrade a pre-existing agent's key to a vault key");
    }

    [Fact]
    public async Task Demote_RemovesKeySlot()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        carol.KeySlotId.Should().NotBeNull();

        await Users.DemoteSuperadminAsync(carol.Id, UserRoles.User, allowOpenRole: true);

        (await UserRepo.GetByIdAsync(carol.Id))!.KeySlotId.Should().BeNull();
        Session.Lock();
        (await Session.UnlockAsync("CarolPass1")).Should().BeFalse();
        (await Session.UnlockAsync("AdminPass1")).Should().BeTrue();
    }

    [Fact]
    public async Task Demote_RefusesToDropTheLastKeySlot()
    {
        // Promote Bob so the "last superadmin" guard passes, but leave his slot unprovisioned —
        // the admin's slot is then the only one that can still open the vault.
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        var admin = (await UserRepo.GetByUsernameAsync("admin"))!;
        var act = async () => await Users.DemoteSuperadminAsync(admin.Id, UserRoles.User, allowOpenRole: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*only remaining way to unlock*");
        (await KeySlots.GetAllAsync()).Should().HaveCount(1);
        (await UserRepo.GetByIdAsync(admin.Id))!.Role.Should().Be(UserRoles.Superadmin);
    }

    [Fact]
    public async Task Demote_RefusesEvenWhenARecoverySlotPadsTheSlotCount()
    {
        // A recovery slot opens only with the recovery key, so it does not keep any superadmin
        // able to unlock with a password — counting rows in tbl_key_slot would wave this through.
        await KeyManagement.AddRecoveryKeyAsync();
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);
        (await KeySlots.GetAllAsync()).Should().HaveCount(2, "admin's slot + the recovery slot");

        var admin = (await UserRepo.GetByUsernameAsync("admin"))!;
        var act = async () => await Users.DemoteSuperadminAsync(admin.Id, UserRoles.User, allowOpenRole: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*only remaining way to unlock*");
        (await UserRepo.GetByIdAsync(admin.Id))!.KeySlotId.Should().NotBeNull();
    }

    [Fact]
    public async Task Delete_RefusesEvenWhenARecoverySlotPadsTheSlotCount()
    {
        await KeyManagement.AddRecoveryKeyAsync();
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);

        var admin = (await UserRepo.GetByUsernameAsync("admin"))!;
        var act = async () => await Users.DeleteUserAsync(admin.Id);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*only remaining way to unlock*");
        (await UserRepo.GetByIdAsync(admin.Id))!.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Demote_AllowedOnceTheOtherSuperadminHasProvisionedTheirSlot()
    {
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);
        await Users.ProvisionMissingKeySlotAsync((await UserRepo.GetByIdAsync(bob.Id))!, "BobPass1");

        var admin = (await UserRepo.GetByUsernameAsync("admin"))!;
        await Users.DemoteSuperadminAsync(admin.Id, UserRoles.User, allowOpenRole: true);

        (await UserRepo.GetByIdAsync(admin.Id))!.KeySlotId.Should().BeNull();
        Session.Lock();
        (await Session.UnlockAsync("BobPass1")).Should().BeTrue();
        (await Session.UnlockAsync("AdminPass1")).Should().BeFalse();
    }

    [Fact]
    public async Task ProvisionMissingKeySlot_LosingARace_DiscardsItsOwnSlot()
    {
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);
        var stale = (await UserRepo.GetByIdAsync(bob.Id))!;

        // A concurrent login provisions first; `stale` still says KeySlotId == null.
        await Users.ProvisionMissingKeySlotAsync((await UserRepo.GetByIdAsync(bob.Id))!, "BobPass1");
        var winner = (await UserRepo.GetByIdAsync(bob.Id))!.KeySlotId;
        var slotsAfterWinner = (await KeySlots.GetAllAsync()).Count;

        (await Users.ProvisionMissingKeySlotAsync(stale, "BobPass1")).Should().BeFalse();

        (await UserRepo.GetByIdAsync(bob.Id))!.KeySlotId.Should().Be(winner);
        (await KeySlots.GetAllAsync()).Should().HaveCount(slotsAfterWinner,
            "the loser's slot would otherwise linger and keep answering to that password forever");
    }

    [Fact]
    public async Task ProvisionMissingKeySlot_DoesNotResurrectAConcurrentlyDemotedUser()
    {
        var bob = await CreateRegularUserAsync();
        await Users.UpdateUserAsync(bob.Id, "Bob", UserRoles.Superadmin);
        var stale = (await UserRepo.GetByIdAsync(bob.Id))!;

        // An admin demotes Bob while his login is still deriving the KEK.
        await Users.DemoteSuperadminAsync(bob.Id, UserRoles.User, allowOpenRole: true);
        var slotsBefore = (await KeySlots.GetAllAsync()).Count;

        (await Users.ProvisionMissingKeySlotAsync(stale, "BobPass1")).Should().BeFalse();

        var stored = (await UserRepo.GetByIdAsync(bob.Id))!;
        stored.Role.Should().Be(UserRoles.User, "the stale in-flight login must not write the old role back");
        stored.KeySlotId.Should().BeNull();
        (await KeySlots.GetAllAsync()).Should().HaveCount(slotsBefore);
    }

    [Fact]
    public async Task RemoveSlot_ClearsTheOwningUsersDanglingReference()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);

        await KeyManagement.RemoveSlotAsync(carol.KeySlotId!.Value);

        (await UserRepo.GetByIdAsync(carol.Id))!.KeySlotId.Should().BeNull(
            "a dangling id makes her look provisioned and suppresses re-provisioning at next login");

        // And re-provisioning now works again.
        (await Users.ProvisionMissingKeySlotAsync((await UserRepo.GetByIdAsync(carol.Id))!, "CarolPass1"))
            .Should().BeTrue();
    }

    [Fact]
    public async Task Update_ReportsPasswordUnapplied_WhenTheRoleIsUnchanged()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);

        var applied = await Users.UpdateUserAsync(carol.Id, "Carol", UserRoles.Superadmin, "Ignored123");

        applied.Should().BeFalse("no promotion happened, so the password was ignored");
        (await Users.AuthenticateAsync("carol", "CarolPass1")).Should().NotBeNull();
        (await Users.AuthenticateAsync("carol", "Ignored123")).Should().BeNull();
    }

    [Fact]
    public async Task Demote_LastSuperadmin_StillRefused()
    {
        var admin = (await UserRepo.GetByUsernameAsync("admin"))!;

        var act = async () => await Users.DemoteSuperadminAsync(admin.Id, UserRoles.User, allowOpenRole: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*last superadmin*");
    }

    [Fact]
    public async Task Promote_ReusesAnOrphanedSlotInsteadOfCreatingASecond()
    {
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        var slotsBefore = (await KeySlots.GetAllAsync()).Count;

        // Simulate a demote that saved the role but never got to drop the slot.
        var stored = (await UserRepo.GetByIdAsync(carol.Id))!;
        stored.Role = UserRoles.User;
        await UserRepo.UpdateAsync(stored);

        await Users.UpdateUserAsync(carol.Id, "Carol", UserRoles.Superadmin);

        (await UserRepo.GetByIdAsync(carol.Id))!.KeySlotId.Should().Be(stored.KeySlotId);
        (await KeySlots.GetAllAsync()).Should().HaveCount(slotsBefore);
    }

    // ---- custom roles -----------------------------------------------------------------

    private async Task CreateCustomRoleAsync(string name = "user-developer")
        => await Roles.CreateAsync(new Role
        {
            Name = name, DisplayName = name, IsSystem = false,
            BasePolicy = RoleBasePolicy.Open, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });

    [Fact]
    public async Task Create_AcceptsACustomRole()
    {
        await CreateCustomRoleAsync();

        var bob = await Users.CreateUserAsync("bob", "Bob", "BobPass1", "user-developer");

        bob.Role.Should().Be("user-developer");
        bob.KeySlotId.Should().BeNull("only superadmins hold a key slot");
    }

    [Fact]
    public async Task Create_StoresTheCanonicalRoleName_NotTheCallersCasing()
    {
        // tbl_role.name is COLLATE NOCASE so "Superadmin" resolves — but almost everything that
        // reads tbl_user.role compares it with an ordinal ==: CallerIdentity's X-User-Role check,
        // the key-slot branch here, FolderAccessService's superadmin bypass. Storing the caller's
        // casing produces a superadmin with no key slot whom the middleware treats as an ordinary
        // user.
        var bob = await Users.CreateUserAsync("bob", "Bob", "BobPass1", "SUPERADMIN");

        bob.Role.Should().Be(UserRoles.Superadmin);
        bob.KeySlotId.Should().NotBeNull("the key-slot branch keys off an ordinal role comparison");
    }

    [Fact]
    public async Task Update_TreatsADifferentlyCasedRoleAsNoChange()
    {
        var bob = await CreateRegularUserAsync();
        var stampBefore = await UserRepo.GetSecurityStampAsync(bob.Id);

        await Users.UpdateUserAsync(bob.Id, "Bob", "USER");

        (await UserRepo.GetByIdAsync(bob.Id))!.Role.Should().Be(UserRoles.User);
        (await UserRepo.GetSecurityStampAsync(bob.Id))
            .Should().Be(stampBefore, "a no-op role edit must not log everyone's sessions out");
    }

    [Fact]
    public async Task Create_RejectsARoleThatDoesNotExist()
    {
        // Roles are rows now, so the check is a lookup rather than a hard-coded pair — but an
        // unknown role must still never reach tbl_user, because it resolves fail-closed.
        var act = async () => await Users.CreateUserAsync("bob", "Bob", "BobPass1", "user-ghost");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Update_RejectsARoleThatDoesNotExist()
    {
        var bob = await CreateRegularUserAsync();

        var act = async () => await Users.UpdateUserAsync(bob.Id, "Bob", "user-ghost");

        await act.Should().ThrowAsync<ArgumentException>();
        (await UserRepo.GetByIdAsync(bob.Id))!.Role.Should().Be(UserRoles.User);
    }

    [Fact]
    public async Task DemotingToACustomRole_HitsTheSameLastSuperadminGuard()
    {
        // Before custom roles, "demote" and "change to the 'user' role" were the same thing, so
        // the guard tested for that exact target. Any move off superadmin is a demotion.
        await CreateCustomRoleAsync();
        var admin = (await UserRepo.GetByUsernameAsync("admin"))!;

        var act = async () => await Users.DemoteSuperadminAsync(admin.Id, "user-developer", allowOpenRole: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*last superadmin*");
    }

    [Fact]
    public async Task DemotingToACustomRole_DropsTheKeySlot()
    {
        await CreateCustomRoleAsync();
        var carol = await Users.CreateUserAsync("carol", "Carol", "CarolPass1", UserRoles.Superadmin);
        var slotId = carol.KeySlotId!.Value;

        await Users.DemoteSuperadminAsync(carol.Id, "user-developer", allowOpenRole: true);

        var updated = (await UserRepo.GetByIdAsync(carol.Id))!;
        updated.Role.Should().Be("user-developer");
        updated.KeySlotId.Should().BeNull();
        (await KeySlots.GetAllAsync()).Should().NotContain(s => s.SlotId == slotId);
    }

    [Fact]
    public async Task ChangingRole_DropsTheCachedFolderRulesImmediately()
    {
        // The ACL cache is keyed per user and holds rules resolved through the PREVIOUS role.
        // Keeping the old (more permissive) answer for the cache TTL after a demotion is a
        // security bug, not a staleness annoyance.
        await CreateCustomRoleAsync("user-locked");
        var folderRepo = new FolderRepository(Factory, ScopeHolder);
        ScopeHolder.Scope = SystemCallerScope.Instance;
        var folderId = Guid.NewGuid();
        await folderRepo.CreateAsync(new Folder
        {
            Id = folderId, Path = "/HR", Name = "HR", ParentPath = "/",
            Status = "A", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await new RoleAclRepository(Factory).AddAsync(new RoleAclEntry
        {
            RoleName = "user-locked", FolderId = folderId,
            Effect = AclEffect.Deny, CreatedAt = DateTime.UtcNow
        });

        var bob = await CreateRegularUserAsync();
        var (deny, allow, _) = await FolderAccess.GetFullAccessInfoAsync(bob.Id);
        FolderAccessService.IsAccessDenied(deny, allow, "/HR").Should().BeFalse();

        await Users.UpdateUserAsync(bob.Id, "Bob", "user-locked");

        (deny, allow, _) = await FolderAccess.GetFullAccessInfoAsync(bob.Id);
        FolderAccessService.IsAccessDenied(deny, allow, "/HR").Should().BeTrue();
    }

    // ─── Username enumeration ───────────────────────────────────────────────

    /// <summary>
    /// A missing account used to return in microseconds while a wrong password for a real one cost
    /// a full Argon2id derivation (~100ms at the configured parameters). That gap is a remote
    /// username oracle: an attacker learns which accounts exist without producing a single failed
    /// login for a real user, then spends the whole login budget on names that are known to work.
    ///
    /// The assertion is deliberately coarse — a hard timing bound would be flaky on shared CI —
    /// but the failure it guards against is not subtle: the unpadded path is two to three orders
    /// of magnitude faster, so requiring the missing-user path to stay within the same order as
    /// the wrong-password path catches a regression while tolerating an overloaded machine.
    /// </summary>
    [Fact]
    public async Task Authenticate_MissingUser_CostsTheSameOrderOfWorkAsAWrongPassword()
    {
        await CreateRegularUserAsync(); // "bob", a real account with a real hash

        // Warm up: first call pays the one-off dummy-hash generation and JIT.
        await Users.AuthenticateAsync("nobody-warmup", "whatever");
        await Users.AuthenticateAsync("bob", "wrongPassword1");

        var wrongPassword = await MeasureAsync(() => Users.AuthenticateAsync("bob", "wrongPassword1"));
        var missingUser = await MeasureAsync(() => Users.AuthenticateAsync("no-such-user", "wrongPassword1"));

        missingUser.Should().BeGreaterThan(wrongPassword / 10,
            "a missing account must not answer an order of magnitude faster than a wrong password — " +
            "that difference is what makes usernames enumerable from outside");
    }

    [Fact]
    public void WarmUpDummyPasswordHash_PreparesHash_SoBurnCostsOneDerivation()
    {
        UserService.WarmUpDummyPasswordHash();
        UserService.IsDummyPasswordHashReady.Should().BeTrue();

        using var count = KeyDerivation.BeginScopedCountForTests();
        UserService.BurnPasswordVerification("wrongPassword1");

        count.Count.Should().Be(1,
            "once warmed up, checking a missing user must pay one Argon2id derivation, not two");
    }

    private static async Task<double> MeasureAsync(Func<Task<User?>> action)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        (await action()).Should().BeNull();
        return sw.Elapsed.TotalMilliseconds;
    }
}
