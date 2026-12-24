using BeeMemoryBank.Core.Embeddings;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Services;

public class ConceptTagService(
    IConceptTagRepository repo,
    IEmbeddingGenerator embeddingGenerator,
    IEventLogger eventLogger)
{
    // Read through the interface (not OnnxEmbeddingGenerator.Version directly) so this Core
    // service does not need to reference the embedding implementation project for a string
    // constant. The interface property is implemented by OnnxEmbeddingGenerator.
    private string ModelVersion => embeddingGenerator.Version;

    public async Task<List<ConceptTagInfo>> ListAsync(string? filter, int limit = 100, int offset = 0)
    {
        if (!string.IsNullOrEmpty(filter) && filter.StartsWith('~'))
        {
            var query = filter[1..].Trim();
            if (string.IsNullOrEmpty(query))
                return await repo.ListAsync(null, limit, offset);
            return await SemanticSearchAsync(query, limit, offset);
        }
        return await repo.ListAsync(filter, limit, offset);
    }

    private async Task<List<ConceptTagInfo>> SemanticSearchAsync(string query, int limit, int offset = 0)
    {
        float[] queryEmbedding;
        try
        {
            // Concept-tag matching is a symmetric similarity comparison (tag name vs. tag name),
            // not asymmetric retrieval -- E5's own model card recommends the "query: " prefix for
            // both sides in that case, so every tag embedding below also uses GenerateQuery.
            queryEmbedding = embeddingGenerator.GenerateQuery(query);
        }
        catch (ModelUnavailableException)
        {
            return await repo.ListAsync(query, limit, offset);
        }
        var allWithEmbeddings = await repo.GetWithEmbeddingsAsync();

        if (allWithEmbeddings.Count == 0)
            return await repo.ListAsync(query, limit, offset);

        // GetWithEmbeddingsAsync is vault-wide (no scope filter); GetAllAsync is scope-filtered.
        // Restrict to visible names BEFORE ranking/windowing, not after -- otherwise Skip(offset)
        // advances over the global rank instead of the caller's visible rank, and a tag the
        // caller can see but that ranks just outside the global top `limit` becomes permanently
        // unreachable through any page.
        var all = await repo.GetAllAsync();
        var visibleNames = new HashSet<string>(all.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

        var scored = new List<(string Name, float Score)>();
        foreach (var ct in allWithEmbeddings)
        {
            if (ct.Embedding == null) continue;
            if (!visibleNames.Contains(ct.Name)) continue;
            var ctEmbedding = BytesToFloats(ct.Embedding);
            var score = CosineSimilarity(queryEmbedding, ctEmbedding);
            scored.Add((ct.Name, score));
        }

        var topNames = scored
            .OrderByDescending(x => x.Score)
            .Skip(offset)
            .Take(limit)
            .Select(x => x.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return all
            .Where(c => topNames.Contains(c.Name))
            .OrderByDescending(c => scored.First(s => s.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase)).Score)
            .ToList();
    }

    /// <summary>
    /// Computes embeddings for genuinely new concept tags in memory before starting a write transaction.
    /// </summary>
    public async Task<Dictionary<string, byte[]>> PrecomputeNewTagEmbeddingsAsync(IEnumerable<string> conceptNames)
    {
        var precomputed = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var names = conceptNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0) return precomputed;

        // Most names are spelled as stored and are found by the index; only for the others are all names read, to find one
        // that differs in the case of its letters.
        var existing = new HashSet<string>(await repo.GetEmbeddedNamesAsync(names), StringComparer.OrdinalIgnoreCase);
        if (!names.TrueForAll(existing.Contains))
            existing.UnionWith(await repo.GetEmbeddedNamesAsync());

        foreach (var name in names)
        {
            if (!existing.Contains(name))
            {
                try
                {
                    var embedding = embeddingGenerator.GenerateQuery(name);
                    precomputed[name] = FloatsToBytes(embedding);
                }
                catch (ModelUnavailableException)
                {
                    break;
                }
            }
        }

        return precomputed;
    }

    public async Task SetForArticleAsync(
        Guid articleId,
        List<string> conceptNames,
        Dictionary<string, byte[]>? precomputedEmbeddings = null,
        System.Data.IDbTransaction? transaction = null)
    {
        if (precomputedEmbeddings == null)
        {
            // Falling through to PrecomputeNewTagEmbeddingsAsync here would run ONNX model
            // inference while the caller's transaction is open, holding its SQLite write lock for
            // however long inference takes. A caller inside a transaction must precompute first
            // and pass the result in.
            if (transaction != null)
                throw new InvalidOperationException(
                    $"{nameof(SetForArticleAsync)} requires precomputed embeddings when called with a transaction — " +
                    $"call {nameof(PrecomputeNewTagEmbeddingsAsync)} before opening the transaction.");
            precomputedEmbeddings = await PrecomputeNewTagEmbeddingsAsync(conceptNames);
        }

        await repo.SetForArticleAsync(articleId, conceptNames, transaction);

        foreach (var (name, embedding) in precomputedEmbeddings)
        {
            await repo.UpdateEmbeddingAsync(name, embedding, ModelVersion, transaction);
        }
    }

    public async Task BackfillEmbeddingsAsync()
    {
        var all = await repo.GetAllAsync();
        var withEmbeddings = await repo.GetWithEmbeddingsAsync();

        // Built with a loop (not ToDictionary) because tbl_concept_tag.name is UNIQUE but not
        // COLLATE NOCASE at the DB level -- every current write path enforces case-insensitive
        // uniqueness before insert, but older rows predating that enforcement can still collide
        // under OrdinalIgnoreCase, which would make ToDictionary throw. Last one wins,
        // which is fine here: this is only a "do I already have a current version?" lookup, not
        // the source of truth.
        var currentVersions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in withEmbeddings)
        {
            currentVersions[c.Name] = c.EmbeddingModelVersion;
        }

        foreach (var concept in all)
        {
            // Needs (re)embedding if it has none yet, or its stored embedding was generated by a
            // model version that no longer matches the active one (e.g. after a model swap) --
            // dimension alone wouldn't catch a same-dimension model swap.
            if (!currentVersions.TryGetValue(concept.Name, out var storedVersion) || storedVersion != ModelVersion)
            {
                // Missing model applies uniformly to every remaining concept - let it
                // propagate rather than retry per-tag; PendingEmbeddingProcessor catches
                // this centrally to avoid per-cycle log spam.
                var embedding = embeddingGenerator.GenerateQuery(concept.Name);
                var bytes = FloatsToBytes(embedding);
                await repo.UpdateEmbeddingAsync(concept.Name, bytes, ModelVersion);
            }
        }
    }

    public Task<List<string>> GetByArticleIdAsync(Guid articleId) => repo.GetByArticleIdAsync(articleId);

    /// <summary>Reads through the given transaction's connection — used to read back the
    /// DB-canonical tag names/casing right after <see cref="SetForArticleAsync"/> in the same
    /// transaction, rather than trusting whatever casing the caller passed in.</summary>
    public Task<List<string>> GetByArticleIdAsync(Guid articleId, System.Data.IDbTransaction? transaction) =>
        repo.GetByArticleIdAsync(articleId, transaction);
    public async Task RenameAsync(string name, string newName)
    {
        using var authoring = await eventLogger.BeginAuthoringAsync();
        // The vector is computed before the write transaction: the model must not run while the database is held.
        byte[]? embedding = null;
        try { embedding = FloatsToBytes(embeddingGenerator.GenerateQuery(newName)); }
        catch (ModelUnavailableException) { }

        await ChangeAsync(
            tx => repo.ThrowIfRenameRefusedAsync(name, newName, tx),
            tx => eventLogger.LogConceptTagRenameAsync(name, newName, tx),
            async (version, tx) =>
            {
                await repo.ApplyTagRenameAsync(name, newName, version, tx);
                if (embedding != null) await repo.UpdateEmbeddingAsync(newName, embedding, ModelVersion, tx);
            });
    }

    public async Task MergeAsync(string source, string target)
    {
        using var authoring = await eventLogger.BeginAuthoringAsync();
        await ChangeAsync(
            tx => repo.ThrowIfMergeRefusedAsync(source, target, tx),
            tx => eventLogger.LogConceptTagMergeAsync(source, target, tx),
            (version, tx) => repo.ApplyTagMergeAsync(source, target, version, tx));
    }

    public async Task DeleteAsync(string name)
    {
        using var authoring = await eventLogger.BeginAuthoringAsync();
        await ChangeAsync(
            tx => repo.ThrowIfDeleteRefusedAsync(name, tx),
            tx => eventLogger.LogConceptTagDeleteAsync(name, tx),
            (version, tx) => repo.ApplyTagDeleteAsync(name, version, tx));
    }

    /// <summary>The operation and its sync event are committed together or not at all.</summary>
    private async Task ChangeAsync(
        Func<System.Data.IDbTransaction, Task> check,
        Func<System.Data.IDbTransaction, Task<RowVersion>> log,
        Func<RowVersion, System.Data.IDbTransaction, Task> apply)
    {
        await repo.InWriteTransactionAsync(async tx =>
        {
            await check(tx);
            await apply(await log(tx), tx);
        });
        eventLogger.SignalSync();
    }

    public Task<List<RelatedArticle>> GetRelatedArticlesAsync(Guid articleId, int limit = RelatedArticle.DefaultLimit, bool includeMeaning = true) => repo.GetRelatedArticlesAsync(articleId, limit, includeMeaning);
    public Task<(int Count, int SharedTagTotal)> GetRelatedTagSummaryAsync(Guid articleId) => repo.GetRelatedTagSummaryAsync(articleId);
    public Task<List<(Guid Id, string Title, string TreePath)>> SearchByConceptAsync(string concept) => repo.SearchByConceptAsync(concept);

    private static float CosineSimilarity(float[] a, float[] b)
    {
        float dot = 0f, normA = 0f, normB = 0f;
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        float denom = MathF.Sqrt(normA) * MathF.Sqrt(normB);
        return denom == 0f ? 0f : dot / denom;
    }

    private static byte[] FloatsToBytes(float[] floats)
    {
        var bytes = new byte[floats.Length * 4];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] BytesToFloats(byte[] bytes)
    {
        var floats = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
        return floats;
    }
}
