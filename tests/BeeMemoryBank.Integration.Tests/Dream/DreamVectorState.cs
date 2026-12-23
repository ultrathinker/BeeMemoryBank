using BeeMemoryBank.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

internal static class DreamVectorState
{
    /// <summary>Records that the article's vector is the one of its current version, as the background processor does.</summary>
    public static async Task MarkVectorCurrentAsync(this IServiceProvider services, Guid articleId)
    {
        var articles = services.GetRequiredService<IArticleRepository>();
        await articles.MarkEmbeddedUnscopedAsync((await articles.GetByIdAsync(articleId))!,
            services.GetRequiredService<IEmbeddingGenerator>().Version, await articles.GetProjectionMatrixStampUnscopedAsync(), fingerprint: null);
    }
}
