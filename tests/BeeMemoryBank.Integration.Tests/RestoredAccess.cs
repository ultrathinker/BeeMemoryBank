using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>What a person may read and write, as the access checks of the product decide it.</summary>
internal sealed record Access(HashSet<string> Deny, HashSet<string> Allow, HashSet<string> ReadOnly)
{
    public bool CanRead(string path) => !FolderAccessService.IsAccessDenied(Deny, Allow, path);

    public bool CanWrite(string path) => !FolderAccessService.IsWriteDenied(Deny, Allow, ReadOnly, path);

    public static async Task<Access> OfAsync(IServiceProvider services, int userId)
    {
        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<FolderAccessService>().InvalidateCache(userId);
        var (deny, allow, readOnly) = await scope.ServiceProvider.GetRequiredService<FolderAccessService>().GetFullAccessInfoAsync(userId);
        return new Access(deny, allow, readOnly);
    }

    public static async Task<Access> OfAsync(DbConnectionFactory factory, int userId)
    {
        var holder = new CallerScopeHolder();
        using var services = new ServiceCollection()
            .AddSingleton<IDbConnectionFactory>(factory)
            .AddSingleton<IUserRepository>(new UserRepository(factory))
            .AddSingleton<IFolderAclRepository>(new FolderAclRepository(factory))
            .AddSingleton<IRoleRepository>(new RoleRepository(factory))
            .AddSingleton<IRoleAclRepository>(new RoleAclRepository(factory))
            .AddSingleton<IFolderRepository>(new FolderRepository(factory, holder))
            .AddSingleton(holder)
            .AddScoped<FolderAccessService>()
            .BuildServiceProvider();
        return await OfAsync(services, userId);
    }

    /// <summary>A person with the role "user".</summary>
    public static Task<int> UserAsync(DbConnectionFactory factory, string name) => new UserRepository(factory).CreateAsync(new User
    {
        Username = name, DisplayName = name, PasswordHash = "x", Role = UserRoles.User, CreatedAt = DateTime.UtcNow,
    });
}
