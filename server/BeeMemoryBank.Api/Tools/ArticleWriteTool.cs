using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync;

namespace BeeMemoryBank.Api.Tools;

internal enum WriteProblem
{
    None,
    NotFound,
    /// <summary>Password-protected: no tool changes its body.</summary>
    Protected,
    ReadOnly,
    Restricted,
    VersionConflict,
    NotAVersion,
    /// <summary>The number of matches of a replacement is not the expected one.</summary>
    CountMismatch,
    /// <summary>Refused by the service for the reason in <see cref="WriteResult.Message"/>.</summary>
    Invalid,
}

/// <summary>How a write ended. Each tool surface words it its own way.</summary>
/// <param name="Article">The article as it was read before (or as created).</param>
/// <param name="Path">The read-only folder.</param>
/// <param name="Message">The text of a refusal (<see cref="WriteProblem.Invalid"/>, <see cref="WriteProblem.VersionConflict"/>).</param>
/// <param name="Number">Append: the new length. Replace: the number of matches.</param>
internal sealed record WriteResult(WriteProblem Problem, Article? Article = null, string? Path = null, string? Message = null, int Number = 0)
{
    public bool Ok => Problem == WriteProblem.None;
}

/// <summary>
/// The bodies of the article write tools, for MCP and the built-in chat alike: the same scope-checked <see cref="ArticleService"/> calls,
/// the same refusals. Whether a write may run at all (a locked vault, the chat's confirmation) is each surface's own gate, before this.
/// </summary>
internal sealed class ArticleWriteTool(ArticleService articleService)
{
    public Task<WriteResult> CreateAsync(string title, string treePath, List<string> tags, string content) => RunAsync(async () =>
    {
        // Tags go INTO the create, not after it: the article row, its tags and the article_create event are written in one
        // transaction, so the event carries the tag set and there is no moment where the article exists untagged.
        var article = await articleService.CreateAsync(title, treePath, tags, content);
        return new WriteResult(WriteProblem.None, article);
    });

    public async Task<WriteResult> UpdateAsync(Guid id, string? title, string? treePath, List<string>? tags, string? content, string? expectedVersion)
    {
        var article = await articleService.GetMetadataAsync(id);
        if (article is null) return new WriteResult(WriteProblem.NotFound);
        if (article.Protected && content is not null) return new WriteResult(WriteProblem.Protected, article);
        return await RunAsync(async () =>
        {
            // null tags leave the tags alone; a given list replaces them, in the same transaction and event.
            await articleService.UpdateAsync(id, title, treePath, tags, content, expectedVersion: expectedVersion);
            return new WriteResult(WriteProblem.None, article);
        }, article, id);
    }

    public Task<WriteResult> AppendAsync(Guid id, string text, string? expectedVersion) => OfBodyAsync(id, async article =>
        new WriteResult(WriteProblem.None, article, Number: await articleService.AppendAsync(id, text, expectedVersion)));

    public Task<WriteResult> PrependAsync(Guid id, string text, string? expectedVersion) => OfBodyAsync(id, async article =>
        new WriteResult(WriteProblem.None, article, Number: await articleService.PrependAsync(id, text, expectedVersion)));

    public Task<WriteResult> ReplaceAsync(Guid id, string search, string replace, string? expectedVersion, int? expectedCount) =>
        OfBodyAsync(id, async article =>
        {
            // Read, count and write happen inside one per-article lock in the service.
            var count = await articleService.ReplaceInAsync(id, search, replace, expectedVersion, expectedCount);
            return new WriteResult(expectedCount is null || expectedCount == count ? WriteProblem.None : WriteProblem.CountMismatch,
                article, Number: count);
        });

    public async Task<WriteResult> DeleteAsync(Guid id)
    {
        var article = await articleService.GetMetadataAsync(id);
        if (article is null) return new WriteResult(WriteProblem.NotFound);
        return await RunAsync(async () =>
        {
            await articleService.DeleteAsync(id);
            return new WriteResult(WriteProblem.None, article);
        }, article, id);
    }

    // A write that changes a body the tools cannot read is refused up front. An ArgumentException here is a version that is none.
    private async Task<WriteResult> OfBodyAsync(Guid id, Func<Article, Task<WriteResult>> write)
    {
        var article = await articleService.GetMetadataAsync(id);
        if (article is null) return new WriteResult(WriteProblem.NotFound);
        if (article.Protected) return new WriteResult(WriteProblem.Protected, article);
        return await RunAsync(() => write(article), article, id, argumentProblem: WriteProblem.NotAVersion);
    }

    private static async Task<WriteResult> RunAsync(
        Func<Task<WriteResult>> write, Article? article = null, Guid id = default, WriteProblem argumentProblem = WriteProblem.Invalid)
    {
        try
        {
            return await write();
        }
        catch (UnauthorizedAccessException ex)
        {
            WriteAclDenial.TryClassify(ex, out var kind, out var path);
            return new WriteResult(kind == WriteAclDenialKind.ReadOnly ? WriteProblem.ReadOnly : WriteProblem.Restricted, article, path);
        }
        catch (KeyNotFoundException) { return new WriteResult(WriteProblem.NotFound, article); }
        catch (VersionConflictException ex)
        {
            return new WriteResult(WriteProblem.VersionConflict, article, Message: VersionConflictMessage.For(id, ex));
        }
        catch (ArgumentException ex) { return new WriteResult(argumentProblem, article, Message: FailureText.Say(ex)); }
        catch (InvalidOperationException ex) { return new WriteResult(WriteProblem.Invalid, article, Message: FailureText.Say(ex)); }
    }
}
