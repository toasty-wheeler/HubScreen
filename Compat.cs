// Small stand-ins for newer .NET APIs so the app builds for .NET Framework 4.8,
// which ships with Windows 10/11 and keeps the exe small.
using System.ComponentModel;

namespace System.Runtime.CompilerServices
{
    [EditorBrowsable(EditorBrowsableState.Never)] internal static class IsExternalInit { }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
    internal sealed class RequiredMemberAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
    internal sealed class CompilerFeatureRequiredAttribute(string featureName) : Attribute
    {
        public string FeatureName { get; } = featureName;
        public bool IsOptional { get; init; }
    }
}

namespace System.Diagnostics.CodeAnalysis
{
    [AttributeUsage(AttributeTargets.Constructor, Inherited = false)]
    internal sealed class SetsRequiredMembersAttribute : Attribute { }
}

namespace System
{
    /// <summary>Index type for ^n indexing (C# 8).</summary>
    internal readonly struct Index
    {
        readonly int value;
        public Index(int value, bool fromEnd = false) => this.value = fromEnd ? ~value : value;
        public static Index FromStart(int value) => new(value);
        public static Index FromEnd(int value) => new(value, true);
        public static Index Start => new(0);
        public static Index End => new(0, true);
        public bool IsFromEnd => value < 0;
        public int Value => value < 0 ? ~value : value;
        public int GetOffset(int length) => value < 0 ? length - ~value : value;
        public static implicit operator Index(int value) => FromStart(value);
    }

    /// <summary>Range type for a..b slicing (C# 8).</summary>
    internal readonly struct Range(Index start, Index end)
    {
        public Index Start { get; } = start;
        public Index End { get; } = end;
        public static Range StartAt(Index start) => new(start, Index.End);
        public static Range EndAt(Index end) => new(Index.Start, end);
        public static Range All => new(Index.Start, Index.End);
        public (int Offset, int Length) GetOffsetAndLength(int length)
        {
            int s = Start.GetOffset(length), e = End.GetOffset(length);
            return (s, e - s);
        }
    }
}

namespace HubScreen
{
    static class Compat
    {
        public static T Clamp<T>(T v, T min, T max) where T : IComparable<T>
            => v.CompareTo(min) < 0 ? min : v.CompareTo(max) > 0 ? max : v;

        public static TValue? GetValueOrDefault<TKey, TValue>(this Dictionary<TKey, TValue> d, TKey key, TValue? fallback = default) where TKey : notnull
            => d.TryGetValue(key, out var v) ? v : fallback;

        public static T? MinBy<T, TKey>(this IEnumerable<T> source, Func<T, TKey> key)
        {
            var cmp = Comparer<TKey>.Default;
            T? best = default; TKey bestKey = default!; bool any = false;
            foreach (var item in source)
            {
                var k = key(item);
                if (!any || cmp.Compare(k, bestKey) < 0) { best = item; bestKey = k; any = true; }
            }
            return best;
        }

        public static IEnumerable<T> TakeLast<T>(this IEnumerable<T> source, int count)
        {
            var list = source as IList<T> ?? source.ToList();
            for (int i = Math.Max(0, list.Count - count); i < list.Count; i++) yield return list[i];
        }

        public static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", "");

        public static void PutU16(byte[] b, int at, int v) { b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); }
        public static void PutU32(byte[] b, int at, uint v)
        {
            b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24);
        }
    }
}
