using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace StutterFix
{
    // Remove before invoking Init: a control can synchronously call back into its panel.
    internal sealed class EditorPanelLazyQueue<TKey, TValue> where TKey : class
    {
        private sealed class Identity : IEqualityComparer<TKey>
        {
            public bool Equals(TKey x, TKey y) => ReferenceEquals(x, y);
            public int GetHashCode(TKey key) => RuntimeHelpers.GetHashCode(key);
        }

        private sealed class Item
        {
            internal TKey Key;
            internal TValue Value;
        }

        private readonly Dictionary<TKey, Item> pending = new Dictionary<TKey, Item>(new Identity());
        private readonly List<Item> order = new List<Item>();
        private int cursor;
        internal int Count => pending.Count;
        internal bool Contains(TKey key) => pending.ContainsKey(key);

        internal void Add(TKey key, TValue value)
        {
            var item = new Item { Key = key, Value = value };
            pending.Add(key, item);
            order.Add(item);
        }

        internal bool TryTake(TKey key, out TValue value)
        {
            if (pending.TryGetValue(key, out var item))
            {
                pending.Remove(key);
                value = item.Value;
                item.Key = null;
                item.Value = default;
                return true;
            }
            value = default;
            return false;
        }

        internal bool TryTakeNext(out TKey key, out TValue value)
        {
            while (cursor < order.Count)
            {
                var item = order[cursor++];
                key = item.Key;
                if (key != null && TryTake(key, out value)) return true;
            }
            key = null;
            value = default;
            return false;
        }

        internal void Clear()
        {
            pending.Clear();
            order.Clear();
            cursor = 0;
        }
    }
}
