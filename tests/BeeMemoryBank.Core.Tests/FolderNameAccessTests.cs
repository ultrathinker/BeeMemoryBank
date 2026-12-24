using System.Reflection;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Core.Tests;

/// <summary>
/// A rename or move carries the folders below along, so each of them has to be one the caller may change; a name a
/// neighbour has is refused; and what was deleted from a closed folder stays closed, in the trash and restored.
/// </summary>
public class FolderNameAccessTests : TestFixture
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", "password");
        await Session.UnlockAsync("password");
        ScopeHolder.Scope = SystemCallerScope.Instance;
    }

    private static HashSet<string> Set(params string[] paths) => new(paths, StringComparer.OrdinalIgnoreCase);

    private void ActAs(string[] denied, string[]? readOnly = null) =>
        ScopeHolder.Scope = new HttpCallerScope(isSuperadmin: false, denyPaths: Set(denied), allowPaths: Set(),
            readOnlyPaths: Set(readOnly ?? []));

    private async Task<Guid> SeedAsync()
    {
        var work = await FolderService.CreateAsync("/Work");
        await FolderService.CreateAsync("/Work/Zebra");
        await FolderService.CreateAsync("/Shared");
        await ArticleService.CreateAsync("Confidential", "/Work/Zebra", [], "body");
        return work.Id;
    }

    private async Task<List<string>> PathsAsync()
    {
        ScopeHolder.Scope = SystemCallerScope.Instance;
        return (await FolderRepo.GetAllActiveAsync()).Select(f => f.Path).Order(StringComparer.Ordinal).ToList();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AFolderWithASubfolderTheCallerMayNotChange_IsNotMovedOrRenamed(bool move, bool readOnlyOnly)
    {
        var work = await SeedAsync();
        if (readOnlyOnly) ActAs([], ["/Work/Zebra"]);
        else ActAs(["/Work/Zebra"]);

        var act = () => move ? FolderService.MoveAsync(work, "/Shared") : FolderService.RenameAsync(work, "Play");

        var refusal = (await act.Should().ThrowAsync<UnauthorizedAccessException>()).Which;
        refusal.Message.Should().Contain("contains a folder you may not change").And.NotContain("Zebra");
        (await PathsAsync()).Should().Equal("/Shared", "/Work", "/Work/Zebra");
    }

    [Fact]
    public async Task AFolderRenamedWhileItIsBeingDeleted_IsNotHalfDeleted()
    {
        var work = await SeedAsync();
        var repo = DispatchProxy.Create<IFolderRepository, BeforeTransaction>();
        var hook = (BeforeTransaction)(object)repo;
        hook.Real = FolderRepo;
        hook.Run = () => FolderService.RenameAsync(work, "Jobs");
        var racing = new FolderService(repo, ArticleRepo, new NodeIdentityRepository(Factory), new NullLamportClock(),
            new NullEventLogger(), FolderAccess, ScopeHolder);

        var act = () => racing.DeleteAsync(work);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed while*");
        (await PathsAsync()).Should().Equal("/Jobs", "/Jobs/Zebra", "/Shared");
    }

    /// <summary>The repository as it is, with something done just before the first write transaction opens.</summary>
    public class BeforeTransaction : DispatchProxy
    {
        public IFolderRepository Real { get; set; } = null!;
        public Func<Task>? Run { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IFolderRepository.InWriteTransactionAsync) || Run is not { } first)
                return method.Invoke(Real, args);
            Run = null;
            return RunFirstAsync(first, () => (Task)method.Invoke(Real, args)!);
        }

        private static async Task RunFirstAsync(Func<Task> first, Func<Task> then)
        {
            await first();
            await then();
        }
    }

    [Fact]
    public async Task ARenameToTheNameOfANeighbour_IsRefused_AndChangesNothing()
    {
        var work = await SeedAsync();

        var act = () => FolderService.RenameAsync(work, "Shared");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already exists*");
        (await PathsAsync()).Should().Equal("/Shared", "/Work", "/Work/Zebra");
    }

    [Fact]
    public async Task ADeletedArticleOfAClosedFolder_StaysClosed_InTheTrashAndRestored()
    {
        var hr = await FolderService.CreateAsync("/HR");
        var article = await ArticleService.CreateAsync("Dismissal", "/HR", [], "body");
        await ArticleService.DeleteAsync(article.Id);
        await FolderService.DeleteAsync(hr.Id);

        ActAs(["/HR"]);
        (await ArticleRepo.GetByIdAsync(article.Id, includeDeleted: true)).Should()
            .BeNull("the title of the trashed article is not for someone its folder is closed to");

        ScopeHolder.Scope = SystemCallerScope.Instance;
        var restored = await Restore().RestoreArticleAsync(article.Id, intoFolder: "/HR");

        (await ArticleRepo.GetByIdAsync(restored.NewArticleId))!.TreePath.Should().Be("/HR");
        ActAs(["/HR"]);
        (await ArticleRepo.GetByIdAsync(restored.NewArticleId)).Should().BeNull();
    }

    [Fact]
    public async Task ATrashedArticle_IsShownByItsFolderAsItStandsNow_AndRestoredThere()
    {
        var plans = await FolderService.CreateAsync("/Plans");
        var article = await ArticleService.CreateAsync("Draft", "/Plans", [], "body");
        await ArticleService.DeleteAsync(article.Id);
        (await SeesAsync(article.Id, "/Other")).Should().BeTrue();
        (await SeesAsync(article.Id, "/Plans")).Should().BeFalse();

        await FolderService.RenameAsync(plans.Id, "Archive");

        (await SeesAsync(article.Id, "/Archive")).Should().BeFalse("the folder the article was in is now called that");
        ActAs(["/Plans"]);
        (await ArticleRepo.GetByIdAsync(article.Id, includeDeleted: true))!.TreePath
            .Should().Be("/Archive", "the old path may have become a folder closed to this person");
        ScopeHolder.Scope = SystemCallerScope.Instance;
        var restored = await Restore().RestoreArticleAsync(article.Id);
        (await ArticleRepo.GetByIdAsync(restored.NewArticleId))!.TreePath.Should().Be("/Archive");
    }

    [Fact]
    public async Task ATrashedArticleWhoseFolderIsGone_IsShownToThoseWhoSeeEverything_AndAsksWhereToGo()
    {
        var hr = await FolderService.CreateAsync("/HR");
        var article = await ArticleService.CreateAsync("Dismissal", "/HR", [], "body");
        await ArticleService.DeleteAsync(article.Id);
        await FolderService.DeleteAsync(hr.Id);
        // Another folder under the old name takes nothing of the old one over.
        await FolderService.CreateAsync("/HR");

        (await SeesAsync(article.Id, "/Other")).Should()
            .BeFalse("no rule can say any more who the folder of the article was open to");
        (await SeesAsync(article.Id)).Should().BeTrue("a caller with no denial and no allow list sees the whole bank");
        var guessed = () => Restore().RestoreArticleAsync(article.Id);
        await guessed.Should().ThrowAsync<RestoreService.FolderRequiredException>();
        var restored = await Restore().RestoreArticleAsync(article.Id, intoFolder: "/Elsewhere");
        (await ArticleRepo.GetByIdAsync(restored.NewArticleId))!.TreePath.Should().Be("/Elsewhere");
    }

    [Fact]
    public async Task ARepeatedDeletion_IsJudgedByTheFolderTheArticleWasDeletedFrom()
    {
        await FolderService.CreateAsync("/Secret");
        var article = await ArticleService.CreateAsync("Draft", "/Secret", [], "body");
        await ArticleService.DeleteAsync(article.Id);
        var row = (await ArticleRepo.GetByIdAsync(article.Id, includeDeleted: true))!;

        ActAs(["/Secret"]);
        var denied = () => ArticleService.DeleteAsync(article.Id);
        await denied.Should().ThrowAsync<UnauthorizedAccessException>("the root is open to this caller, the folder is not");
        ActAs([], ["/Secret"]);
        var readOnly = () => ArticleService.DeleteAsync(article.Id);
        await readOnly.Should().ThrowAsync<ReadOnlyAccessException>();
        ActAs(["/Other"]);
        await ArticleService.DeleteAsync(article.Id);

        ScopeHolder.Scope = SystemCallerScope.Instance;
        (await ArticleRepo.GetByIdAsync(article.Id, includeDeleted: true)).Should().BeEquivalentTo(row,
            "a deletion of what is deleted changes nothing");
    }

    private RestoreService Restore() => new(ArticleRepo, FolderRepo, ArticleService, FolderService,
        new ConceptTagService(new ConceptTagRepository(Factory, ScopeHolder), new FakeEmbeddingGenerator(), new NullEventLogger()),
        Session);

    private async Task<bool> SeesAsync(Guid article, params string[] denied)
    {
        ActAs(denied);
        var seen = await ArticleRepo.GetByIdAsync(article, includeDeleted: true) != null;
        ScopeHolder.Scope = SystemCallerScope.Instance;
        return seen;
    }
}
