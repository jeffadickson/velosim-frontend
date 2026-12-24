using System.Runtime.CompilerServices;

namespace Vfe.Uhdm;

/// <summary>
/// Decides which nodes of a graph go into its file, and under which number.
/// </summary>
/// <remarks>
/// Elaboration makes a new type, range and constant for every use, so most nodes of a large design are copies: NVDLA has
/// a million types and three million constants. Copies that are equal in everything but their parent are saved once.
/// Nodes that nothing refers to any more are left out. Both apply only to the kinds listed here, whose parent and
/// identity mean nothing to a reader. The exception is a constant that is a condition, as in <c>if (0)</c>: readers keep
/// what they know about a branch, such as its coverage counters, under its condition, so each one stays a node of its own.
/// </remarks>
internal static class UhdmSharing
{
    /// <summary>Marks <see cref="UhdmNode.SaveIndex"/> of a copy. The other bits are the number of the node saved for it.</summary>
    public const uint Copy = 1u << 31;

    private const uint Unreached = uint.MaxValue;
    private const uint Reached = uint.MaxValue - 1;

    // In this order, so that what a node refers to is settled before the node itself.
    private static readonly UhdmObjectType[] Shareable =
    [
        UhdmObjectType.Constant, UhdmObjectType.Range,
        UhdmObjectType.LogicTypespec, UhdmObjectType.BitTypespec, UhdmObjectType.ByteTypespec,
        UhdmObjectType.ShortIntTypespec, UhdmObjectType.IntTypespec, UhdmObjectType.LongIntTypespec,
        UhdmObjectType.IntegerTypespec, UhdmObjectType.TimeTypespec, UhdmObjectType.RealTypespec,
        UhdmObjectType.ShortRealTypespec, UhdmObjectType.StringTypespec,
        UhdmObjectType.RefTypespec,
    ];

    private static bool MayDrop(UhdmObjectType type) =>
        type is UhdmObjectType.RefObj or UhdmObjectType.LogicNet || Shareable.Contains(type);

    /// <summary>
    /// Numbers the nodes from 1 within their type and returns how many of each type are saved. A node that is left out
    /// gets 0. Call <see cref="Clear"/> when the numbers are no longer needed.
    /// </summary>
    public static Dictionary<uint, int> Number(Dictionary<uint, List<UhdmNode>> factories)
    {
        foreach (var (_, list) in factories)
            foreach (var node in list) node.SaveIndex = Unreached;
        var conditions = new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
        MarkReached(factories, conditions);

        var counts = new Dictionary<uint, int>(factories.Count);
        foreach (var type in Shareable)
            if (factories.TryGetValue((uint)type, out var list)) counts[(uint)type] = NumberShared(list, conditions);
        foreach (var (type, list) in factories)
        {
            if (counts.ContainsKey(type)) continue;
            int count = 0;
            foreach (var node in list) node.SaveIndex = node.SaveIndex == Reached ? (uint)++count : 0;
            counts[type] = count;
        }
        return counts;
    }

    public static void Clear(Dictionary<uint, List<UhdmNode>> factories)
    {
        foreach (var (_, list) in factories)
            foreach (var node in list) node.SaveIndex = 0;
    }

    private static void MarkReached(Dictionary<uint, List<UhdmNode>> factories, HashSet<UhdmNode> conditions)
    {
        var pending = new Stack<UhdmNode>();
        // Unreached also says that the node belongs to this graph.
        void Reach(UhdmNode? node)
        {
            if (node is not { SaveIndex: Unreached }) return;
            node.SaveIndex = Reached;
            pending.Push(node);
        }

        // A graph without a design is a fragment, and all of it is wanted.
        bool fragment = !factories.TryGetValue((uint)UhdmObjectType.Design, out var designs) || designs.Count == 0;
        foreach (var (type, list) in factories)
        {
            if (!fragment && MayDrop((UhdmObjectType)type)) continue;
            foreach (var root in list)
            {
                Reach(root);
                while (pending.TryPop(out var node))
                {
                    Reach(node.Parent);
                    if (Condition(node) is { ObjectType: UhdmObjectType.Constant } condition) conditions.Add(condition);
                    foreach (ref readonly var slot in node.SetSlots)
                    {
                        if (slot.Ref is UhdmNode one) Reach(one);
                        else if (slot.Ref is List<UhdmNode> many)
                            foreach (var item in many) Reach(item);
                    }
                }
            }
        }
    }

    /// <summary>What a statement or a conditional operator decides on.</summary>
    private static UhdmNode? Condition(UhdmNode node)
    {
        if (node.ObjectType != UhdmObjectType.Operation) return node.GetFieldRef("VpiCondition");
        return node.GetFieldInt("VpiOpType") == UhdmVpi.VpiConditionOp && node.GetFieldList("Operands") is [var first, ..] ? first : null;
    }

    private static int NumberShared(List<UhdmNode> list, HashSet<UhdmNode> conditions)
    {
        int count = 0;
        var saved = new Dictionary<UhdmNode, uint>(SameContent.Instance);
        foreach (var node in list)
        {
            if (node.SaveIndex != Reached)
            {
                node.SaveIndex = 0;
                continue;
            }
            // A named type belongs to the scope that declares it.
            bool single = node.ObjectType == UhdmObjectType.Constant ? conditions.Contains(node) : node.Name.Length > 0;
            if (single) node.SaveIndex = (uint)++count;
            else if (saved.TryGetValue(node, out uint index)) node.SaveIndex = index | Copy;
            else
            {
                saved.Add(node, (uint)++count);
                node.SaveIndex = (uint)count;
            }
        }
        return count;
    }

    /// <summary>Compares nodes of one type by everything that is saved, except their parent and their id.</summary>
    private sealed class SameContent : IEqualityComparer<UhdmNode>
    {
        public static readonly SameContent Instance = new();

        public bool Equals(UhdmNode? a, UhdmNode? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null || a.Present != b.Present || a.LineNo != b.LineNo || a.ColumnNo != b.ColumnNo ||
                a.EndLineNo != b.EndLineNo || a.EndColumnNo != b.EndColumnNo || a.File != b.File) return false;
            var left = a.SetSlots;
            var right = b.SetSlots;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i].Scalar != right[i].Scalar) return false;
                object? x = left[i].Ref, y = right[i].Ref;
                if (ReferenceEquals(x, y)) continue;
                bool same = (x, y) switch
                {
                    (string s, string t) => s == t,
                    (UhdmNode m, UhdmNode n) => SameTarget(m, n),
                    (List<UhdmNode> m, List<UhdmNode> n) => SameTargets(m, n),
                    _ => false,
                };
                if (!same) return false;
            }
            return true;
        }

        public int GetHashCode(UhdmNode node)
        {
            var hash = new HashCode();
            hash.Add(node.Present);
            hash.Add(node.LineNo);
            hash.Add(node.ColumnNo);
            foreach (ref readonly var slot in node.SetSlots)
            {
                hash.Add(slot.Scalar);
                switch (slot.Ref)
                {
                    case string text: hash.Add(text); break;
                    case UhdmNode one: hash.Add(TargetHash(one)); break;
                    case List<UhdmNode> many:
                        hash.Add(many.Count);
                        foreach (var item in many) hash.Add(TargetHash(item));
                        break;
                }
            }
            return hash.ToHashCode();
        }

        private static bool SameTargets(List<UhdmNode> a, List<UhdmNode> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!SameTarget(a[i], b[i])) return false;
            return true;
        }

        private static bool SameTarget(UhdmNode a, UhdmNode b) =>
            ReferenceEquals(a, b) || (Settled(a) && Settled(b) && a.SaveIndex << 1 == b.SaveIndex << 1 && a.ObjectType == b.ObjectType);

        // A node that isn't numbered yet is equal only to itself.
        private static int TargetHash(UhdmNode node) =>
            Settled(node) ? HashCode.Combine(node.SaveIndex << 1, node.ObjectType) : 0;

        private static bool Settled(UhdmNode node) => node.SaveIndex is not (0 or Unreached or Reached);
    }
}
