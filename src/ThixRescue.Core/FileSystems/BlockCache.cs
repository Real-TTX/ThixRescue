namespace ThixRescue.Core.FileSystems;

/// <summary>The blocks of a file system that were read last, up to a number of bytes. Safe for several threads; nobody may change a block he got from it.</summary>
internal sealed class BlockCache<TKey>(long limit)
    where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, byte[] Data)>> _blocks = [];
    private readonly LinkedList<(TKey Key, byte[] Data)> _order = [];
    private long _size;

    public byte[]? Find(TKey key)
    {
        lock (_blocks)
        {
            if (!_blocks.TryGetValue(key, out var found))
            {
                return null;
            }

            _order.Remove(found);
            _order.AddFirst(found);
            return found.Value.Data;
        }
    }

    public void Keep(TKey key, byte[] data)
    {
        lock (_blocks)
        {
            if (_blocks.ContainsKey(key))
            {
                return;
            }

            _blocks[key] = _order.AddFirst((key, data));
            _size += data.Length;
            while (_size > limit && _order.Last is { } last)
            {
                _order.RemoveLast();
                _blocks.Remove(last.Value.Key);
                _size -= last.Value.Data.Length;
            }
        }
    }
}
