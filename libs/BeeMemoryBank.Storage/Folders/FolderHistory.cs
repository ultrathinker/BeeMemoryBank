using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Storage.Folders;

/// <summary>
/// What a node keeps between events, so that an article write or deletion does not fold all writes again. A folder
/// operation is taken by building the history anew.
///
/// <para>The rule it keeps: an article operation means what the folders of its own time say, and those are made by the
/// folder operations and by the writes that made a folder (<c>shaping</c>). Every other write only reads them and leaves
/// the ids it derives. So adding an operation that makes nothing changes nothing for any other; adding one that does (or
/// that gives an id named before) is followed by reading again everything made after it, which is the fold of all
/// resumed from that time.</para>
/// </summary>
internal sealed class FolderHistory
{
    private static readonly Comparer<FolderOp> Order = Comparer<FolderOp>.Create(FolderOp.InOrder);

    private readonly List<FolderOp> _shaping = [];
    private readonly List<FolderOp> _articles = [];
    private readonly Dictionary<Guid, (FolderOp Op, Guid? Folder)> _writes = [];
    private readonly Dictionary<Guid, (FolderOp Op, Guid? Folder)> _lookups = [];
    private readonly Dictionary<Guid, (Guid Folder, RowVersion Since)> _learned = [];

    // Ids operations have named that no folder had by then.
    private readonly HashSet<Guid> _unknown = [];

    // The operation whose folder the caller asked for, and that folder.
    private FolderOp? _asked;
    private TreeFolder? _answer;

    // The folders as the shaping operations older than some time left them, moved forward as later times are asked for.
    private FolderTree _past;
    private int _pastTaken;

    private FolderHistory()
    {
        Tree = new FolderTree(_learned);
        _past = new FolderTree(_learned);
    }

    /// <summary>The folders after all operations.</summary>
    public FolderTree Tree { get; private set; }

    /// <summary>How often operations were read again for a write, how many of them, and how often the past started over.</summary>
    public (int Replays, long Reread, int Restarts) Cost { get; private set; }

    public static FolderHistory Build(IEnumerable<FolderOp> operations)
    {
        var history = new FolderHistory();
        foreach (var operation in FolderTree.Ordered(operations))
        {
            var article = operation.Kind is FolderOpKind.Write or FolderOpKind.Lookup;
            history.Remember(operation);
            var (shaped, folder) = history.Tree.Apply(operation);
            if (shaped) history._shaping.Add(operation);
            if (!article) continue;
            history._articles.Add(operation);
            history.Note(operation, folder);
        }
        return history;
    }

    /// <summary>
    /// The folder of an id that only <see cref="FolderTree.ById(Guid?, RowVersion)"/> finds: a write gave it, and was read
    /// again without being folded again, so the folder itself does not list it.
    /// </summary>
    public TreeFolder? LearnedOwner(Guid id) =>
        Tree.ById(id) == null && _learned.TryGetValue(id, out var learned) ? Tree.ById(learned.Folder) : null;

    public bool HasWrite(Guid articleId) => _writes.ContainsKey(articleId);

    /// <summary>A deletion has named a place for the article.</summary>
    public bool HasTrashPlace(Guid articleId) => _lookups.ContainsKey(articleId);

    /// <summary>The live folder of the article's newest write; null for the root.</summary>
    public TreeFolder? FolderOf(Guid articleId) =>
        _writes.TryGetValue(articleId, out var write) && Tree.ById(write.Folder) is { IsAlive: true } folder ? folder : null;

    /// <summary>As <see cref="FolderTree.TrashPlaceOf"/>.</summary>
    public TreeFolder? TrashPlaceOf(Guid articleId)
    {
        if (!_lookups.TryGetValue(articleId, out var place)) return null;
        if ((Tree.TakenOver(place.Op) ?? Tree.ById(place.Folder)) is not { Purged: false } folder) return null;
        return _writes.TryGetValue(articleId, out var write) && write.Op.Version.IsNewerThan(place.Op.Version) ? null : folder;
    }

    /// <summary>Takes one article write or deletion and says which folder it meant; null for the root or none.</summary>
    public TreeFolder? Add(FolderOp article)
    {
        (_asked, _answer) = (article, null);
        Add([article]);
        _asked = null;
        // Replaying may have left the tree it was first found in.
        return Tree.ById(_answer?.BirthId);
    }

    /// <summary>A folder operation newer than everything here: applied to the folders as they are.</summary>
    public void Append(FolderOp operation)
    {
        Remember(operation);
        Tree.Apply(operation);
        _shaping.Add(operation);
    }

    /// <summary>The history of the same operations and one more folder operation, from the start.</summary>
    public FolderHistory With(FolderOp operation) =>
        Build(_shaping.Where(o => o.Kind is not (FolderOpKind.Write or FolderOpKind.Lookup)).Concat(_articles).Append(operation));

    /// <summary>The writes that made a folder.</summary>
    public IEnumerable<FolderOp> Creators => _shaping.Where(o => o.Kind == FolderOpKind.Write);

    /// <summary>
    /// A write that makes a folder although newer ones are here changes nothing for them when no folder operation is newer
    /// than it and it takes no name a folder has left: they find the folder it made where they made their own.
    /// </summary>
    public bool OnlyAdds(FolderOp write) =>
        !_shaping.Any(o => o.Kind is not FolderOpKind.Write && FolderOp.InOrder(o, write) > 0) && !Tree.TakesAVacatedName(write.Path);

    public bool Knows(Guid id) => Tree.ById(id) != null || _learned.ContainsKey(id);

    /// <summary>
    /// The ids to watch for from now on: those still without a folder. A write that gives one of them a folder is followed
    /// by reading again what was made after it.
    /// </summary>
    public void Watch(IEnumerable<Guid> ids)
    {
        _unknown.Clear();
        _unknown.UnionWith(ids.Where(id => !Knows(id)));
    }

    /// <summary>More article writes and deletions, of any version; what has to be read again for them is read once.</summary>
    public void Add(IReadOnlyCollection<FolderOp> articles)
    {
        if (articles.Any(a => a.Kind is not (FolderOpKind.Write or FolderOpKind.Lookup)))
            throw new ArgumentException("A folder operation is taken by building the history anew.", nameof(articles));
        var added = articles.Distinct().ToList();
        added.Sort(Order);
        foreach (var article in added)
        {
            // One that is here already is only read again.
            var at = _articles.BinarySearch(article, Order);
            if (at >= 0 && _articles[at] == article) continue;
            _articles.Insert(at < 0 ? ~at : at, article);
            Remember(article);
        }
        foreach (var article in added)
            if (!TryRead(article))
            {
                // Everything from here on, the rest of what was added included.
                Replay(article);
                return;
            }
    }

    /// <summary>Takes an operation that changes nothing for the others; false when it is not one.</summary>
    private bool TryRead(FolderOp op)
    {
        if (op.Path == "/") return !Note(op, null);

        // It names a folder that is here and was there then.
        if ((Tree.ById(op.FolderId, op.Version) ?? Tree.ById(op.Key, op.Version)) is { Revived: false } named
            && (named.DeletedAt is not { } deleted || deleted.IsNewerThan(op.Version)))
            return !Note(op, named);

        var folders = _shaping.Count == 0 || op.Version.IsNewerThan(_shaping[^1].Version) ? Tree : Past(op.Version);
        var found = folders.Find(op);
        // A write with nowhere to go makes a folder.
        if (found == null && op.Kind == FolderOpKind.Write) return false;
        return !Note(op, found);
    }

    /// <summary>The fold of all, resumed at <paramref name="from"/>.</summary>
    private void Replay(FolderOp from)
    {
        var first = _articles.BinarySearch(from, Order);
        // Newer than everything: the folders of now are those of its time.
        var newest = first == _articles.Count - 1 && (_shaping.Count == 0 || FolderOp.InOrder(_shaping[^1], from) < 0);
        var folders = newest ? Tree : Past(from.Version);
        var next = newest ? _shaping.Count : _pastTaken;
        Cost = (Cost.Replays + 1, Cost.Reread + _articles.Count - first, Cost.Restarts);

        for (var i = first; i < _articles.Count; i++)
        {
            var op = _articles[i];
            while (next < _shaping.Count && FolderOp.InOrder(_shaping[next], op) < 0)
                folders.Apply(_shaping[next++]);

            TreeFolder? folder;
            var shapes = next < _shaping.Count && _shaping[next] == op;
            if (shapes || op.Kind == FolderOpKind.Write && op.Path != "/" && folders.Find(op) == null)
            {
                (_, folder) = folders.Apply(op);
                if (!shapes) _shaping.Insert(next, op);
                next++;
            }
            else
            {
                folder = op.Path == "/" ? null : folders.Find(op);
            }
            Note(op, folder);
        }
        while (next < _shaping.Count)
            folders.Apply(_shaping[next++]);

        Tree = folders;
        (_past, _pastTaken) = (new FolderTree(_learned), 0);
    }

    /// <summary>The folders as the operations older than <paramref name="time"/> left them.</summary>
    private FolderTree Past(RowVersion time)
    {
        if (_pastTaken > 0 && !time.IsNewerThan(_shaping[_pastTaken - 1].Version))
        {
            (_past, _pastTaken) = (new FolderTree(_learned), 0);
            Cost = (Cost.Replays, Cost.Reread, Cost.Restarts + 1);
        }
        while (_pastTaken < _shaping.Count && time.IsNewerThan(_shaping[_pastTaken].Version))
            _past.Apply(_shaping[_pastTaken++]);
        return _past;
    }

    private void Remember(FolderOp op)
    {
        // A write that made its folder names it for the first time itself.
        if (op.FolderId is { } id && Tree.ById(id) == null && !(op.Kind == FolderOpKind.Write && FolderTree.MadeItsFolder(op)))
            _unknown.Add(id);
        if (op.Key is { } key && Tree.ById(key) == null) _unknown.Add(key);
    }

    /// <summary>
    /// Keeps where the operation is, when it is the article's newest, and the ids a write gives its folders. Says whether
    /// one of those had been named before.
    /// </summary>
    private bool Note(FolderOp op, TreeFolder? folder)
    {
        var named = false;
        if (_asked != null && op == _asked) _answer = folder;
        var write = op.Kind == FolderOpKind.Write;
        if (write && folder != null)
            foreach (var (at, path) in FolderTree.Chain(folder, op.Path))
            {
                var id = FolderTree.ImplicitId(path, op.Version);
                _learned[id] = (at.BirthId, op.Version);
                named |= _unknown.Remove(id);
            }

        if (op.ArticleId is not { } article) return named;
        var newest = write ? _writes : _lookups;
        // The root has no id.
        if (!newest.TryGetValue(article, out var known) || FolderOp.InOrder(known.Op, op) <= 0)
            newest[article] = (op, folder is { Parent: not null } ? folder.BirthId : null);
        return named;
    }
}
