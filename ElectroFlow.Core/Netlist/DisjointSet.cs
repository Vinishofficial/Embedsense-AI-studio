namespace ElectroFlow.Core.Netlist;

/// <summary>
/// Generic Disjoint-Set (Union-Find) data structure with path compression and union by rank.
/// </summary>
public sealed class DisjointSet<T> where T : notnull
{
    private readonly Dictionary<T, T> _parent;
    private readonly Dictionary<T, int> _rank;

    public DisjointSet(IEqualityComparer<T>? comparer = null)
    {
        var cmp = comparer ?? EqualityComparer<T>.Default;
        _parent = new Dictionary<T, T>(cmp);
        _rank = new Dictionary<T, int>(cmp);
    }

    public void MakeSet(T item)
    {
        if (_parent.ContainsKey(item)) return;
        _parent[item] = item;
        _rank[item] = 0;
    }

    public T Find(T item)
    {
        MakeSet(item);
        T root = item;
        while (!EqualityComparer<T>.Default.Equals(_parent[root], root))
            root = _parent[root];

        T curr = item;
        while (!EqualityComparer<T>.Default.Equals(_parent[curr], root))
        {
            T next = _parent[curr];
            _parent[curr] = root;
            curr = next;
        }
        return root;
    }

    public void Union(T a, T b)
    {
        T ra = Find(a);
        T rb = Find(b);
        if (EqualityComparer<T>.Default.Equals(ra, rb)) return;

        int rankA = _rank[ra];
        int rankB = _rank[rb];
        if (rankA < rankB)
        {
            _parent[ra] = rb;
        }
        else if (rankA > rankB)
        {
            _parent[rb] = ra;
        }
        else
        {
            _parent[rb] = ra;
            _rank[ra] = rankA + 1;
        }
    }

    public bool Connected(T a, T b) => EqualityComparer<T>.Default.Equals(Find(a), Find(b));
}
