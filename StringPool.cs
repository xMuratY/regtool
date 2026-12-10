namespace RegTool;

/// <summary>Simple growable array (class so it can be shared by reference without copy pitfalls).</summary>
internal sealed class GrowList<T>
{
    public T[] Items;
    public int Count;

    public GrowList(int capacity) => Items = new T[Math.Max(4, capacity)];

    public int Add(in T item)
    {
        if (Count == Items.Length) Array.Resize(ref Items, Items.Length * 2);
        Items[Count] = item;
        return Count++;
    }
}

/// <summary>
/// Deduplicating string pool that stores all characters in one contiguous buffer.
/// Strings are added from spans, so repeated names/data ("InprocServer32", "Apartment", ...) never allocate.
/// Not thread safe: each scanner thread owns one.
/// </summary>
internal sealed class StringPoolBuilder
{
    private char[] _chars = new char[1 << 16];
    private int _charCount;
    private int[] _offsets = new int[1 << 12]; // _offsets[i] = start of string i, _offsets[Count] = _charCount
    private int[] _hashes = new int[1 << 12];
    private int[] _buckets = new int[1 << 13]; // id + 1, 0 = empty
    private int _count;

    public int Count => _count;
    public int CharCount => _charCount;

    public ReadOnlySpan<char> Get(int id) => _chars.AsSpan(_offsets[id], _offsets[id + 1] - _offsets[id]);

    public int Add(ReadOnlySpan<char> s)
    {
        int h = string.GetHashCode(s);
        int mask = _buckets.Length - 1;
        int i = h & mask;
        while (true)
        {
            int b = _buckets[i];
            if (b == 0) break;
            int id = b - 1;
            if (_hashes[id] == h && Get(id).SequenceEqual(s)) return id;
            i = (i + 1) & mask;
        }

        int newId = _count;
        if (newId + 2 > _offsets.Length)
        {
            Array.Resize(ref _offsets, _offsets.Length * 2);
            Array.Resize(ref _hashes, _hashes.Length * 2);
        }
        if (_charCount + s.Length > _chars.Length)
        {
            long want = Math.Max((long)_chars.Length * 2, (long)_charCount + s.Length);
            Array.Resize(ref _chars, (int)Math.Min(want, Array.MaxLength));
        }
        s.CopyTo(_chars.AsSpan(_charCount));
        _offsets[newId] = _charCount;
        _charCount += s.Length;
        _offsets[newId + 1] = _charCount;
        _hashes[newId] = h;
        _buckets[i] = newId + 1;
        _count++;

        if (_count * 2 > _buckets.Length) Rehash();
        return newId;
    }

    private void Rehash()
    {
        var nb = new int[_buckets.Length * 2];
        int mask = nb.Length - 1;
        for (int id = 0; id < _count; id++)
        {
            int i = _hashes[id] & mask;
            while (nb[i] != 0) i = (i + 1) & mask;
            nb[i] = id + 1;
        }
        _buckets = nb;
    }

    /// <summary>Copies the characters to <paramref name="dest"/> at <paramref name="charBase"/> and writes rebased offsets.</summary>
    public void CopyTo(char[] dest, int charBase, int[] offsets, int idBase)
    {
        Array.Copy(_chars, 0, dest, charBase, _charCount);
        for (int i = 0; i < _count; i++) offsets[idBase + i] = charBase + _offsets[i];
    }

    /// <summary>Releases memory once merged.</summary>
    public void Clear()
    {
        _chars = []; _offsets = []; _hashes = []; _buckets = [];
    }
}

/// <summary>Immutable merged string table used by the index.</summary>
public sealed class StringTable
{
    public readonly char[] Chars;
    public readonly int[] Offsets; // length Count + 1
    public readonly byte[] Flags;  // RegFormat.Flag* usage bits

    public StringTable(char[] chars, int[] offsets, byte[] flags)
    {
        Chars = chars; Offsets = offsets; Flags = flags;
    }

    public int Count => Offsets.Length - 1;
    public ReadOnlySpan<char> Span(int id) => Chars.AsSpan(Offsets[id], Offsets[id + 1] - Offsets[id]);
    public string Get(int id) => new(Span(id));
}
