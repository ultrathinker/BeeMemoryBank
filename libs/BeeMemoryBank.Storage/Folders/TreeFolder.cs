using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Storage.Folders;

/// <summary>
/// One folder of the <see cref="FolderTree"/>. Its path follows from the folders above it. Folders that hold one name under
/// one parent stay apart: the one that came first has the name, the others are shown as "name (2)", "name (3)" while they
/// share it.
/// </summary>
internal sealed class TreeFolder
{
    private readonly Dictionary<string, List<TreeFolder>> _slots = new(StringComparer.Ordinal);
    private Dictionary<TreeFolder, string>? _numbered;
    private int _sharing;

    private readonly HashSet<Guid> _ids = [];

    /// <summary>Every id the folder is known by: nodes that made one folder apart, or without an operation, differ.</summary>
    public IReadOnlyCollection<Guid> Ids => _ids;

    /// <summary>The id a new row of this folder takes: the first it was created with, else the first derived one.</summary>
    public Guid RowId { get; private set; }

    private bool _createdById;

    /// <summary>An id the folder has had from the moment it was made: it finds the folder in a tree of any later time.</summary>
    public Guid BirthId { get; set; }

    /// <summary>Null for the root only.</summary>
    public TreeFolder? Parent { get; private set; }

    /// <summary>The name the last operation asked for.</summary>
    public string BaseName { get; private set; } = "";

    /// <summary>The name the folder had when it was deleted.</summary>
    private string? _deadName;

    /// <summary>When the folder was made, or last changed by an operation on it.</summary>
    public RowVersion Version { get; set; }

    /// <summary>An operation on folders has set <see cref="Version"/>; false while the folder is only there because of writes.</summary>
    public bool Explicit { get; set; }
    public RowVersion? DeletedAt { get; private set; }

    /// <summary>It was deleted and has come back: what it was at an earlier time cannot be told from what it is.</summary>
    public bool Revived { get; private set; }

    public bool Purged { get; set; }

    /// <summary>Stands in for a parent of a deleted row that has none; never shown.</summary>
    public bool Ghost { get; init; }

    public bool IsAlive => DeletedAt == null;

    public TreeFolder? BornIn { get; init; }
    public string? BornName { get; init; }

    private RowVersion _arrived;

    /// <summary>The folder that last left a name below this one by a rename or move, and when.</summary>
    public Dictionary<string, (TreeFolder Folder, RowVersion Version)> Left { get; } = new(StringComparer.Ordinal);

    /// <summary>The folder deleted last under a name below this one, to hang deleted rows on.</summary>
    public Dictionary<string, TreeFolder> Gone { get; } = new(StringComparer.Ordinal);

    public string Name => Parent == null ? "" : _deadName ?? Parent.ShownName(this);
    public string Path => Parent == null ? "" : Parent.Path + "/" + Name;

    public void Adopt(Guid id, bool created)
    {
        _ids.Add(id);
        if (created && !_createdById)
        {
            RowId = id;
            _createdById = true;
        }
        else if (_ids.Count == 1)
        {
            RowId = id;
        }
    }

    /// <summary>The id has gone to another folder.</summary>
    public void Drop(Guid id) => _ids.Remove(id);

    private string ShownName(TreeFolder child) =>
        _slots[child.BaseName][0] == child ? child.BaseName : Numbered()[child];

    private Dictionary<TreeFolder, string> Numbered()
    {
        if (_numbered != null) return _numbered;
        var taken = new HashSet<string>(_slots.Keys, StringComparer.Ordinal);
        _numbered = [];
        foreach (var folder in _slots.Values.SelectMany(holders => holders.Skip(1))
                     .Order(Comparer<TreeFolder>.Create(ByArrival)))
            for (var n = 2; ; n++)
            {
                var name = $"{folder.BaseName} ({n})";
                if (!taken.Add(name)) continue;
                _numbered[folder] = name;
                break;
            }
        return _numbered;
    }

    private static int ByArrival(TreeFolder x, TreeFolder y)
    {
        if (x._arrived != y._arrived) return x._arrived.IsNewerThan(y._arrived) ? 1 : -1;
        var order = string.CompareOrdinal(x.BaseName, y.BaseName);
        return order != 0 ? order : x.RowId.CompareTo(y.RowId);
    }

    /// <summary>The live folder shown under this name below this one.</summary>
    public TreeFolder? Child(string name)
    {
        if (_slots.TryGetValue(name, out var holders)) return holders[0];
        return _sharing == 0 ? null : Numbered().FirstOrDefault(n => n.Value == name).Key;
    }

    /// <summary>The folder that was made under this name here and still asks for it.</summary>
    public TreeFolder? MadeHere(string name) =>
        _slots.TryGetValue(name, out var holders) ? holders.FirstOrDefault(f => f.BornIn == this && f.BornName == name) : null;

    public List<TreeFolder> Children() => _slots.Values.SelectMany(holders => holders).ToList();

    public bool IsUnder(TreeFolder other)
    {
        for (var at = Parent; at != null; at = at.Parent)
            if (at == other) return true;
        return false;
    }

    /// <summary>Puts the folder under <paramref name="parent"/>, after those that have the name already.</summary>
    public void Attach(TreeFolder parent, string name, RowVersion version)
    {
        Revived |= DeletedAt != null;
        Parent = parent;
        BaseName = name;
        DeletedAt = null;
        _deadName = null;
        _arrived = version;
        if (!parent._slots.TryGetValue(name, out var holders)) parent._slots[name] = holders = [];
        else parent._sharing++;
        holders.Add(this);
        parent._numbered = null;
    }

    /// <summary>Takes a live folder out from under its parent and tells the name it was shown by.</summary>
    public string Detach()
    {
        var parent = Parent!;
        var shown = parent.ShownName(this);
        var holders = parent._slots[BaseName];
        holders.Remove(this);
        if (holders.Count == 0) parent._slots.Remove(BaseName);
        else parent._sharing--;
        parent._numbered = null;
        return shown;
    }

    public void MarkDeleted(string name, RowVersion version)
    {
        DeletedAt = version;
        Version = version;
        Explicit = true;
        _deadName = name;
    }

    /// <summary>A folder that is only ever seen deleted: a row from before the history, or the stand-in for one.</summary>
    public static TreeFolder Dead(TreeFolder parent, string name, RowVersion version, bool ghost = false)
    {
        var folder = new TreeFolder { Parent = parent, BaseName = name, BornIn = parent, BornName = name, Ghost = ghost };
        folder.MarkDeleted(name, version);
        return folder;
    }
}
