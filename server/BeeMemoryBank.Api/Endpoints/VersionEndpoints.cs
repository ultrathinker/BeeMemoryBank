using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using System.Security.Cryptography;

namespace BeeMemoryBank.Api.Endpoints;

public static class VersionEndpoints
{
    public static void MapVersionEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/articles").WithTags("Versions").RequireInternalKey();

        group.MapGet("/{id:guid}/versions", async (Guid id, HttpContext ctx, IArticleVersionRepository versionRepo, ArticleService svc) =>
        {
            var article = await svc.GetMetadataAsync(id);
            if (article == null)
                return Results.NotFound(new ErrorResponse($"Article {id} not found"));

            var versions = await versionRepo.GetByArticleIdAsync(id);
            return Results.Ok(versions.Select(v => new
            {
                id = v.Id,
                versionNumber = v.VersionNumber,
                title = v.Title,
                treePath = v.TreePath,
                updatedBy = v.UpdatedBy,
                createdAt = v.CreatedAt,
                // Set for a text an edit from another node took the place of: "replaced", "conflict" or "unknown".
                replacedKind = v.ReplacedKind
            }));
        });

        group.MapGet("/{id:guid}/versions/{versionNumber:int}", async (Guid id, int versionNumber, HttpContext ctx, IArticleVersionRepository versionRepo, SessionService session, ArticleService svc) =>
        {
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);

            var article = await svc.GetMetadataAsync(id);
            if (article == null)
                return Results.NotFound(new ErrorResponse($"Article {id} not found"));

            var version = await versionRepo.GetAsync(id, versionNumber);
            if (version == null)
                return Results.NotFound(new ErrorResponse($"Version {versionNumber} not found for article {id}"));

            // No earlier text of a protected article is given out, whatever the row itself holds: a readable one may
            // be left from before the protection (a node of an older release). We have no passphrase here.
            string content;
            if (article.Protected)
            {
                content = ProtectedNotice;
            }
            else
            {
                // Candidate DEKs (current, then retired) — a version row right after a rotation may
                // still be wrapped under the previous master key, just like the article body.
                content = svc.DecryptVersionContent(version);
                // A version sealed under a password the article had then: a notice, never the raw ciphertext.
                if (ProtectedContentCodec.IsProtected(content))
                    content = ProtectedNotice;
            }

            return Results.Ok(new
            {
                id = version.Id,
                versionNumber = version.VersionNumber,
                title = version.Title,
                treePath = version.TreePath,
                content,
                createdAt = version.CreatedAt
            });
        });

        // Puts the text of a version back: an ordinary save (a new version of the current text, one event). A protected
        // article takes its password, and the text is sealed under it again: readable text never replaces a sealed body.
        group.MapPost("/{id:guid}/versions/{versionNumber:int}/restore", async (Guid id, int versionNumber, RestoreVersionRequest req,
            HttpContext ctx, IArticleVersionRepository versionRepo, SessionService session, ArticleService svc, FolderAccessService folderAccess) =>
        {
            var (article, error) = await ArticleEndpoints.WriteGateAsync(id, ctx, svc, session, folderAccess);
            if (error != null) return error;

            var version = await versionRepo.GetAsync(id, versionNumber);
            if (version == null)
                return Results.NotFound(new ErrorResponse($"Version {versionNumber} not found for article {id}"));

            var content = svc.DecryptVersionContent(version);
            var sealedVersion = ProtectedContentCodec.IsProtected(content);
            var needsPassphrase = article!.Protected || sealedVersion;
            // A version keeps the password it was saved with, the article has the current one.
            var versionPassphrase = string.IsNullOrEmpty(req.VersionPassphrase) ? req.Passphrase : req.VersionPassphrase;
            if ((article.Protected && string.IsNullOrEmpty(req.Passphrase)) || (sealedVersion && string.IsNullOrEmpty(versionPassphrase)))
                return Results.Json(new ErrorResponse("Enter the article's password to restore this version.", "PassphraseRequired"), statusCode: 400);
            if (needsPassphrase && ArticleEndpoints.ThrottlePassphraseAttempt(ctx, id) is { } throttled) return throttled;

            if (sealedVersion)
            {
                try
                {
                    content = ProtectedContentCodec.Unwrap(content, versionPassphrase!);
                }
                catch (CryptographicException)
                {
                    return Results.Json(new ErrorResponse(
                        "This password does not open this version. A version saved under an earlier password opens only with that one.",
                        "VersionPassphraseRequired"), statusCode: 401);
                }
            }

            try
            {
                await svc.SaveAsync(id, new ArticleSave
                {
                    Content = content,
                    Passphrase = article.Protected ? req.Passphrase : null,
                    ExpectedVersion = req.ExpectedVersion
                });
            }
            catch (CryptographicException) when (article.Protected)
            {
                return sealedVersion && string.IsNullOrEmpty(req.VersionPassphrase)
                    ? Results.Json(new ErrorResponse(
                        "That password opens this version, but the article has another one now. Enter the current password, and this one as the version's.",
                        "VersionPassphraseRequired"), statusCode: 401)
                    : Results.Json(new ErrorResponse("Wrong password of the article."), statusCode: 401);
            }
            if (needsPassphrase) ArticleEndpoints.PassphraseAttemptSucceeded(ctx, id);
            return Results.Ok(new { restored = true });
        });
    }

    private const string ProtectedNotice = "🔒 This version belongs to a password-protected article and cannot be displayed here.";
}
