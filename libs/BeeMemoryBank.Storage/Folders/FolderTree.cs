using System.Security.Cryptography;
using System.Text;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Storage.Folders;

/// <summary>
/// What folders there are and which one each article is in, as a function of the operations known: nothing depends on the
/// order they arrived in. They are applied by version, and a Lamport time is above everything its author held, so no
/// operation is ever late here.
///
/// <para>An operation finds its folder, in turn: by an id it names; by the folder its own node made under that path, while
/// that keeps the name; by the path, going on to the folder that last left a name by a rename or move. A write does not go
/// on where its writer knew of that rename, nor at the last name when the folder it names is one it made itself.</para>
/// </summary>
internal sealed class FolderTree
{
    private readonly TreeFolder _root = new();
    private readonly List<TreeFolder> _all = [];
    private readonly Dictionary<Guid, (TreeFolder Folder, RowVersion Since)> _byId = [];
    private readonly Dictionary<(Guid Node, string Path), (TreeFolder Folder, RowVersion Since)> _madeBy = [];
    private readonly Dictionary<Guid, (TreeFolder Folder, RowVersion Version)> _writes = [];
    private readonly Dictionary<Guid, (TreeFolder? Folder, FolderOp Lookup)> _places = [];

    // Ids that rows taken over from before the history give.
    private readonly HashSet<Guid> _rowIds = [];

    // Ids that article writes gave to folders, by a history that does not fold those writes again.
    private readonly IReadOnlyDictionary<Guid, (Guid Folder, RowVersion Since)>? _learned;

    public FolderTree(IReadOnlyDictionary<Guid, (Guid Folder, RowVersion Since)>? learned = null) => _learned = learned;

    public static FolderTree Build(IEnumerable<FolderOp> operations)
    {
        var tree = new FolderTree();
        foreach (var operation in Ordered(operations)) tree.Apply(operation);
        return tree;
    }

    public static List<FolderOp> Ordered(IEnumerable<FolderOp> operations)
    {
        var ordered = operations.Distinct().ToList();
        ordered.Sort(FolderOp.InOrder);
        return ordered;
    }

    /// <summary>Every folder, deleted ones too.</summary>
    public IEnumerable<TreeFolder> Folders => _all.Where(f => !f.Purged && !f.Ghost);

    public TreeFolder? ById(Guid? id) => id is { } known && _byId.TryGetValue(known, out var entry) ? entry.Folder : null;

    /// <summary>The folder of this id, when the id was known already at <paramref name="time"/>.</summary>
    public TreeFolder? ById(Guid? id, RowVersion time)
    {
        if (id is not { } known) return null;
        if (_byId.TryGetValue(known, out var entry) && time.IsNewerThan(entry.Since)) return entry.Folder;
        return _learned != null && _learned.TryGetValue(known, out var learned) && time.IsNewerThan(learned.Since)
            ? ById(learned.Folder)
            : null;
    }

    /// <summary>The folder of the article's newest write; null for the root, also when that folder has been deleted.</summary>
    public TreeFolder? FolderOf(Guid articleId) =>
        _writes.TryGetValue(articleId, out var write) && write.Folder is { IsAlive: true, Parent: not null } folder ? folder : null;

    /// <summary>
    /// The folder the newest deletion that names one saw, when nothing was written since; null when it is not known. The
    /// folder may be deleted by now.
    /// </summary>
    public TreeFolder? TrashPlaceOf(Guid articleId)
    {
        if (!_places.TryGetValue(articleId, out var place)) return null;
        var folder = TakenOver(place.Lookup) ?? place.Folder;
        if (folder is null or { Purged: true }) return null;
        return _writes.TryGetValue(articleId, out var write) && write.Version.IsNewerThan(place.Lookup.Version) ? null : folder;
    }

    /// <summary>
    /// The folder a deletion names by an id that only a row from before the history gives: the row may be newer than the
    /// deletion, and it is that folder all the same. Null when the deletion names its folder otherwise. Writes are not
    /// looked up this way.
    /// </summary>
    public TreeFolder? TakenOver(FolderOp lookup)
    {
        if (ById(lookup.FolderId, lookup.Version) != null) return null;
        if (lookup.FolderId is { } id && _rowIds.Contains(id)) return ById(id);
        return lookup.Key is { } key && _rowIds.Contains(key) && ById(key, lookup.Version) == null ? ById(key) : null;
    }

    /// <summary>
    /// One more operation, newer than what it depends on. Says whether it shaped the tree (made or changed a folder, or
    /// gave one an id) and, for a write or a lookup, which folder it means.
    /// </summary>
    public (bool Shaped, TreeFolder? Folder) Apply(FolderOp operation)
    {
        switch (operation.Kind)
        {
            case FolderOpKind.Create: ApplyCreate(operation); break;
            case FolderOpKind.Relocate: ApplyRelocate(operation); break;
            case FolderOpKind.Delete: ApplyDelete(operation); break;
            case FolderOpKind.Purge: ApplyPurge(operation); break;
            case FolderOpKind.Row: ApplyRow(operation); break;
            case FolderOpKind.Write: return ApplyWrite(operation);
            case FolderOpKind.Lookup:
                var place = Find(operation);
                if (operation.ArticleId is { } article) _places[article] = (place, operation);
                return (false, place);
        }
        return (true, null);
    }

    /// <summary>The folder <paramref name="operation"/> means, without changing anything; null when there is none.</summary>
    public TreeFolder? Find(FolderOp operation)
    {
        if (operation.Path == "/" && operation.FolderId == null) return _root;
        if (operation.Kind == FolderOpKind.Lookup)
            return Named(operation) ?? OwnOf(operation) ?? Walk(operation.Path, null, false);
        if (operation.Kind != FolderOpKind.Write)
            return Given(operation.FolderId, operation) ?? Given(operation.Key, operation) ?? OwnOf(operation)
                   ?? Walk(operation.Path, null, false);

        if (operation.Path == "/") return _root;
        if (Named(operation) is { } named)
        {
            // Written after the deletion: a new folder of the same name keeps it.
            return named.IsAlive ? named : Walk(ParentOf(operation.Path), operation.Base, false)?.Child(LeafOf(operation.Path));
        }
        var made = MadeItsFolder(operation);
        return (made ? null : OwnOf(operation)) ?? Walk(operation.Path, operation.Base, made);
    }

    /// <summary>A folder has left a name on this path by a rename or move, and a new one there would be found before it.</summary>
    public bool TakesAVacatedName(string path)
    {
        var at = _root;
        foreach (var part in Parts(path))
        {
            if (at.Left.ContainsKey(part)) return true;
            if (at.Child(part) is not { } next) break;
            at = next;
        }
        return false;
    }

    /// <summary>A writer whose folder carries the id its own write would give a new one found no folder at that path.</summary>
    public static bool MadeItsFolder(FolderOp write) => write.FolderId == ImplicitId(write.Path, write.Version);

    /// <summary>The id of a folder nobody created by name: from the path and the write or operation that made it.</summary>
    public static Guid ImplicitId(string path, RowVersion version) =>
        Derived($"folder\n{path}\n{version.LamportTs}\n{version.SourceNodeId:D}");

    /// <summary>The shared id of a folder taken over from before the history, by the path of its row.</summary>
    public static Guid RowKey(string path) => Derived($"row\n{FolderOp.Canonical(path)}");

    private static Guid Derived(string text) => new(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));

    // ── Operations ─────────────────────────────────────────────────────────────

    private void ApplyCreate(FolderOp op)
    {
        if ((Given(op.FolderId, op) ?? Given(op.Key, op)) is { } known)
        {
            if (known.Purged) return;
            // Created again after its deletion: it comes back, and only it.
            if (!known.IsAlive) Revive(known, op);
            (known.Version, known.Explicit) = (op.Version, true);
            return;
        }
        if (op.Path == "/") return;

        var parent = Make(ParentOf(op.Path), op.Version);
        var name = LeafOf(op.Path);
        // Two folders made apart under one name are one; one that came there by a rename, or was deleted, is another.
        var folder = parent.MadeHere(name);
        if (folder == null)
        {
            folder = New(parent, name, op.Version, op.Path, op.FolderId);
        }
        else
        {
            Register(folder, op.FolderId!.Value, op.Version, created: true);
            Register(folder, ImplicitId(op.Path, op.Version), op.Version);
            folder.Version = op.Version;
        }
        folder.Explicit = true;
        if (op.Key is { } key) Register(folder, key, op.Version);
        _madeBy[(op.Version.SourceNodeId, op.Path)] = (folder, op.Version);
    }

    private void ApplyRelocate(FolderOp op)
    {
        // Not known and not there: the operation itself says the folder was.
        var folder = Find(op) ?? Make(op.Path, op.Version);
        if (folder == _root) return;
        Learn(folder, op);
        var passed = Chain(folder, op.Path).ToList();
        if (folder.IsAlive)
        {
            var newPath = op.NewPath!;
            (folder.Version, folder.Explicit) = (op.Version, true);
            if (op.How == RelocateKind.Rename)
            {
                Place(folder, folder.Parent!, LeafOf(newPath), op.Version);
            }
            else if (!GoesIntoItself(folder, ParentOf(newPath)))
            {
                var parent = Make(ParentOf(newPath), op.Version);
                Place(folder, parent, op.How == RelocateKind.Move ? folder.BaseName : LeafOf(newPath), op.Version);
            }
        }
        // After the parents are made: an id that a new one at the old name takes is that one's, as on the author's node.
        Pass(passed, op);
    }

    private void ApplyDelete(FolderOp op)
    {
        var folder = Find(op);
        if (folder == null || folder == _root) return;
        Learn(folder, op);
        Pass(folder, op);
        // Deleted already: what a write has made at the path since is another folder, and stays.
        if (!folder.IsAlive) return;
        Remove(folder, folder.Name, op.Version);
    }

    /// <summary>The sender's id for a folder found by another way: what it says next about that id means this one.</summary>
    private void Learn(TreeFolder folder, FolderOp op)
    {
        if (op.FolderId is { } id && Given(id, op) == null) Register(folder, id, op.Version);
    }

    private void ApplyPurge(FolderOp op)
    {
        if (Given(op.FolderId, op) is not { } folder) return;
        if (folder.IsAlive) Remove(folder, folder.Name, op.Version);
        folder.Purged = true;
        foreach (var below in _all.Where(f => f.IsUnder(folder)))
            below.Purged = true;
    }

    private (bool Shaped, TreeFolder Folder) ApplyWrite(FolderOp op)
    {
        var made = op.Path != "/" && MadeItsFolder(op);
        var folder = Find(op);
        var created = folder == null;
        if (folder == null)
        {
            if (Named(op) is { IsAlive: false })
            {
                var parent = Make(ParentOf(op.Path), op.Version, op.Base, register: false);
                folder = New(parent, LeafOf(op.Path), op.Version, op.Path);
                _madeBy[(op.Version.SourceNodeId, op.Path)] = (folder, op.Version);
            }
            else
            {
                folder = Make(op.Path, op.Version, op.Base, literalLeaf: made, register: false);
            }
        }

        // Any write may be the one that made its folders on some node, whose rows then carry the ids it derives: every
        // write gives them to the folders it passes.
        Pass(folder, op);
        if (op.ArticleId is { } article) _writes[article] = (folder, op.Version);
        return (created, folder);
    }

    /// <summary>The ids the operation derives for the folders on its path: a node where it made them knows them so.</summary>
    private void Pass(TreeFolder folder, FolderOp op) => Pass(Chain(folder, op.Path), op);

    private void Pass(IEnumerable<(TreeFolder Folder, string Path)> passed, FolderOp op)
    {
        foreach (var (at, path) in passed)
            Register(at, ImplicitId(path, op.Version), op.Version);
    }

    /// <summary>The folder and those above it, each with the part of <paramref name="path"/> that led to it.</summary>
    public static IEnumerable<(TreeFolder Folder, string Path)> Chain(TreeFolder folder, string path)
    {
        for (var at = folder; at.Parent != null && path != "/"; at = at.Parent, path = ParentOf(path))
            yield return (at, path);
    }

    private void ApplyRow(FolderOp op)
    {
        if (op.Path == "/") return;
        var name = LeafOf(op.Path);
        _rowIds.Add(op.FolderId!.Value);
        if (op.Key is { } row) _rowIds.Add(row);
        if (Given(op.FolderId, op) is { } known)
        {
            if (known.Purged) return;
            if (op.Deleted)
            {
                if (known.IsAlive) Remove(known, known.Name, op.Version);
            }
            else if (!GoesIntoItself(known, ParentOf(op.Path)))
            {
                (known.Version, known.Explicit) = (op.Version, true);
                if (!known.IsAlive) Revive(known, op);
                else Place(known, Make(ParentOf(op.Path), op.Version), name, op.Version);
            }
            if (op.Key is { } shared) Share(known, shared, op.Version);
            return;
        }

        TreeFolder folder;
        if (op.Deleted)
        {
            var parent = _root;
            foreach (var part in Parts(ParentOf(op.Path)))
                parent = parent.Child(part) ?? parent.Gone.GetValueOrDefault(part) ?? Stand(parent, part, op.Version);
            folder = TreeFolder.Dead(parent, name, op.Version);
            _all.Add(folder);
            parent.Gone[name] = folder;
            Register(folder, op.FolderId!.Value, op.Version, created: true);
        }
        else
        {
            var parent = Make(ParentOf(op.Path), op.Version);
            folder = parent.MadeHere(name) ?? New(parent, name, op.Version, op.Path, op.FolderId);
            Register(folder, op.FolderId!.Value, op.Version, created: true);
            Register(folder, ImplicitId(op.Path, op.Version), op.Version);
            (folder.Version, folder.Explicit) = (op.Version, true);
        }
        if (op.Key is { } key) Share(folder, key, op.Version);
    }

    /// <summary>The key of a path goes with its live row; among rows that are all deleted, with the one deleted last.</summary>
    private void Share(TreeFolder folder, Guid key, RowVersion since)
    {
        if (!_byId.TryGetValue(key, out var known) || known.Folder == folder)
        {
            Register(folder, key, since);
            return;
        }
        if (known.Folder.IsAlive || !folder.IsAlive && !since.IsNewerThan(known.Since)) return;
        known.Folder.Drop(key);
        _byId[key] = (folder, since);
        folder.Adopt(key, created: false);
    }

    // ── Folders ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The folder a folder operation means by an id, in a tree that holds only what came before it: its own ids, and those
    /// writes before it have left with the history.
    /// </summary>
    private TreeFolder? Given(Guid? id, FolderOp op)
    {
        if (ById(id) is { } folder) return folder;
        return id is { } known && _learned != null && _learned.TryGetValue(known, out var learned) && op.Version.IsNewerThan(learned.Since)
            ? ById(learned.Folder)
            : null;
    }

    /// <summary>The folder an article operation names, by an id its writer could have had: one known by then.</summary>
    private TreeFolder? Named(FolderOp op) => ById(op.FolderId, op.Version) ?? ById(op.Key, op.Version);

    private TreeFolder? OwnOf(FolderOp op) =>
        _madeBy.TryGetValue((op.Version.SourceNodeId, op.Path), out var own) && op.Version.IsNewerThan(own.Since)
        && own.Folder.IsAlive && own.Folder.BaseName == LeafOf(op.Path)
            ? own.Folder
            : null;

    private static TreeFolder? Next(TreeFolder at, string name, RowVersion? knownUpTo, bool follow) =>
        at.Child(name)
        ?? (follow && at.Left.TryGetValue(name, out var left) && left.Folder.IsAlive
            && (knownUpTo == null || left.Version.IsNewerThan(knownUpTo.Value))
                ? left.Folder
                : null);

    private TreeFolder? Walk(string path, RowVersion? knownUpTo, bool literalLeaf)
    {
        var at = _root;
        var parts = Parts(path);
        for (var i = 0; i < parts.Length; i++)
        {
            if (Next(at, parts[i], knownUpTo, follow: !(literalLeaf && i == parts.Length - 1)) is not { } next) return null;
            at = next;
        }
        return at;
    }

    /// <summary>A folder cannot go into itself: of two moves that cross, the first one stands.</summary>
    private bool GoesIntoItself(TreeFolder folder, string parentPath)
    {
        var at = _root;
        foreach (var part in Parts(parentPath))
        {
            if (Next(at, part, null, follow: true) is not { } next) break;
            at = next;
        }
        return at == folder || at.IsUnder(folder);
    }

    /// <summary>The folder at <paramref name="path"/>, made with its parents where there is none.</summary>
    private TreeFolder Make(string path, RowVersion version, RowVersion? knownUpTo = null, bool literalLeaf = false,
        bool register = true)
    {
        var at = _root;
        var written = "";
        var parts = Parts(path);
        for (var i = 0; i < parts.Length; i++)
        {
            written += "/" + parts[i];
            if (Next(at, parts[i], knownUpTo, follow: !(literalLeaf && i == parts.Length - 1)) is { } next)
            {
                at = next;
                // The author may have made a row of its own for it, by this operation.
                if (register) Register(at, ImplicitId(written, version), version);
                continue;
            }
            at = New(at, parts[i], version, written);
            _madeBy[(version.SourceNodeId, written)] = (at, version);
        }
        return at;
    }

    private TreeFolder New(TreeFolder parent, string name, RowVersion version, string writtenPath, Guid? createdAs = null)
    {
        var folder = new TreeFolder { BornIn = parent, BornName = name, Version = version };
        if (createdAs is { } id) Register(folder, id, version, created: true);
        var derived = ImplicitId(writtenPath, version);
        // A new folder has an id of its own even where another was given this one (two operations of one version).
        while (_byId.ContainsKey(derived)) derived = Derived(derived.ToString("D"));
        Register(folder, derived, version);
        folder.Attach(parent, name, version);
        _all.Add(folder);
        return folder;
    }

    private void Revive(TreeFolder folder, FolderOp op)
    {
        var parent = Make(ParentOf(op.Path), op.Version);
        folder.Attach(parent, LeafOf(op.Path), op.Version);
    }

    private static void Place(TreeFolder folder, TreeFolder parent, string name, RowVersion version)
    {
        if (parent == folder.Parent && name == folder.BaseName) return;
        var from = folder.Parent!;
        var shown = folder.Detach();
        if (from.Child(shown) == null) from.Left[shown] = (folder, version);
        folder.Attach(parent, name, version);
    }

    private TreeFolder Stand(TreeFolder parent, string name, RowVersion version) =>
        parent.Gone[name] = TreeFolder.Dead(parent, name, version, ghost: true);

    private void Register(TreeFolder folder, Guid id, RowVersion since, bool created = false)
    {
        if (!_byId.TryGetValue(id, out var known))
        {
            _byId[id] = (folder, since);
            if (folder.BirthId == Guid.Empty) folder.BirthId = id;
        }
        else if (known.Folder != folder)
        {
            // Another folder's already: an id stands for one, and a row id must find its folder.
            if (folder.Ids.Count > 0) return;
        }
        else if (known.Since.IsNewerThan(since))
        {
            _byId[id] = (folder, since);
        }
        folder.Adopt(id, created);
    }

    /// <param name="shown">The name the folder had when the deletion reached it, before any sibling went.</param>
    private static void Remove(TreeFolder folder, string shown, RowVersion version)
    {
        var parent = folder.Parent!;
        var below = folder.Children().Select(child => (Folder: child, child.Name)).ToList();
        folder.Detach();
        folder.MarkDeleted(shown, version);
        if (parent.Child(shown) == null) parent.Left.Remove(shown);
        parent.Gone[shown] = folder;
        foreach (var (child, name) in below)
            Remove(child, name, version);
    }

    // ── Paths ──────────────────────────────────────────────────────────────────

    private static string[] Parts(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static string ParentOf(string path)
    {
        var index = path.LastIndexOf('/');
        return index <= 0 ? "/" : path[..index];
    }

    private static string LeafOf(string path) => path[(path.LastIndexOf('/') + 1)..];
}
