using System.Text;
using System.Threading;

namespace LinqToDB.Internal.DataProvider
{
	/// <summary>
	/// PROTOTYPE: a process-wide one-slot cache of the MultipleRows <see cref="StringBuilder"/>, enabled by
	/// <c>PROTO_L2D_BUILDER=1</c>. Reusing the builder means it grows its chunks once. After the first
	/// <c>Length = HeaderSize</c> reset it is a single contiguous chunk, so later batches and later calls append
	/// without new chunks, and resets no longer allocate a capacity-preserving array. Builders above
	/// <see cref="MaxRetainedChars"/> aren't kept, which bounds the retained memory. Concurrent copies just
	/// miss the slot and allocate as before.
	/// </summary>
	static class ProtoBuilderCache
	{
		public const int MaxRetainedChars = 2_000_000;

		static StringBuilder? _cached;

		public static StringBuilder Rent()
		{
			if (!System.Data.Common.Proto.ProtoSwitches.Linq2DbPooledBuilder)
				return new StringBuilder();

			var sb = Interlocked.Exchange(ref _cached, null);

			if (sb == null)
				return new StringBuilder();

			sb.Length = 0; // single chunk after its first use, so this doesn't allocate
			return sb;
		}

		public static void Return(StringBuilder sb)
		{
			if (System.Data.Common.Proto.ProtoSwitches.Linq2DbPooledBuilder && sb.Capacity <= MaxRetainedChars)
				Volatile.Write(ref _cached, sb);
		}
	}
}
