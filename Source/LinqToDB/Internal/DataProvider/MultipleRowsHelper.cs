using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Internal.Extensions;
using LinqToDB.Internal.SqlProvider;
using LinqToDB.SqlQuery;
using LinqToDB.Mapping;
using System.Globalization;

namespace LinqToDB.Internal.DataProvider
{
	public class MultipleRowsHelper<T> : MultipleRowsHelper
		where T : notnull
	{
		public MultipleRowsHelper(ITable<T> table, DataOptions options, Func<DataOptions, DbDataType, object?, bool>? convertToParameter)
			: base(table.DataContext, options, typeof(T), convertToParameter)
		{
			TableName = BasicBulkCopy.GetTableName(SqlBuilder, options.BulkCopyOptions, table);
		}
	}

	public abstract class MultipleRowsHelper
	{
		protected MultipleRowsHelper(IDataContext dataConnection, DataOptions options, Type entityType, Func<DataOptions, DbDataType, object?, bool>? convertToParameter)
		{
			OriginalContext = dataConnection;
			DataConnection  = dataConnection is DataConnection dc
				? dc
				: dataConnection is DataContext dx
					? dx.GetDataConnection()
					: throw new ArgumentException($"Must be of {nameof(DataConnection)} or {nameof(DataContext)} type but was {dataConnection.GetType()}", nameof(dataConnection));

			MappingSchema   = dataConnection.MappingSchema;
			Options         = options;
			SqlBuilder      = DataConnection.DataProvider.CreateSqlBuilder(MappingSchema, DataConnection.Options);
			Descriptor      = MappingSchema.GetEntityDescriptor(entityType, options.ConnectionOptions.OnEntityDescriptorCreated);
			Columns         = Descriptor.Columns
				.Where(c => !c.SkipOnInsert || (c.IsIdentity && options.BulkCopyOptions.KeepIdentity == true))
				.ToArray();
			//TODO: check how to remove SqlDataType here
			ColumnTypes   = Columns.Select(c => new SqlDataType(c).Type).ToArray();
			ParameterName = "p";
			BatchSize     = Math.Max(10, Options.BulkCopyOptions.MaxBatchSize ?? 1000);

			if (convertToParameter != null)
				ConvertToParameter = convertToParameter;
		}

		public readonly ISqlBuilder         SqlBuilder;
		public readonly IDataContext        OriginalContext;
		public readonly DataConnection      DataConnection;
		public readonly MappingSchema       MappingSchema;
		public readonly DataOptions         Options;
		public readonly EntityDescriptor    Descriptor;
		public readonly ColumnDescriptor[]  Columns;
		public readonly DbDataType[]        ColumnTypes;
		public          string?             TableName;
		public readonly string              ParameterName;

		public readonly List<DataParameter> Parameters    = new ();
		public readonly StringBuilder       StringBuilder = ProtoBuilderCache.Rent();
		public readonly BulkCopyRowsCopied  RowsCopied    = new ();

		public int CurrentCount;
		public int ParameterIndex;
		public int HeaderSize;
		public int BatchSize;
		public int LastRowStringIndex;
		public int LastRowParameterIndex;

		private static readonly Func<DataOptions, DbDataType, object?, bool> _defaultConvertToParameter = (o, _, _) => o.BulkCopyOptions.UseParameters;

		public bool SuppressCloseAfterUse { get; set; }

		protected Func<DataOptions, DbDataType, object?, bool> ConvertToParameter { get; } = _defaultConvertToParameter;

		public void SetHeader()
		{
			HeaderSize = StringBuilder.Length;
		}

		public virtual void BuildColumns(
			object                                 item,
			bool                                   castParameters                = false,
			bool                                   castAllRows                   = false,
			bool                                   castFirstRowLiteralOnUnionAll = false,
			Func<ColumnDescriptor, bool>?          castLiteral                   = null)
		{
			for (var i = 0; i < Columns.Length; i++)
			{
				var column = Columns[i];
				var type   = ColumnTypes[i];
				var value  = column.GetProviderValue(item);

				var position = StringBuilder.Length;

				if (ConvertToParameter(Options, type, value) || !MappingSchema.TryConvertToSql(StringBuilder, type, Options, value))
				{
					var name = SqlBuilder.ConvertInline(string.Equals(ParameterName, "?", StringComparison.Ordinal) ? ParameterName : string.Create(CultureInfo.InvariantCulture, $"{ParameterName}{++ParameterIndex}"), ConvertType.NameToQueryParameter);

					if (castParameters && (CurrentCount == 0 || castAllRows))
					{
						AddValueCasted(name, type);
					}
					else
					{
						StringBuilder.Append(name);
					}

					if (value is DataParameter dataParameter)
						value = dataParameter.Value;

					Parameters.Add(new DataParameter(
						SqlBuilder.ConvertInline(string.Equals(ParameterName, "?", StringComparison.Ordinal) ? ParameterName : string.Create(CultureInfo.InvariantCulture, $"p{ParameterIndex}"), ConvertType.NameToQueryParameter),
						value, type.DataType, type.DbType)
					{
						Size      = type.Length,
						Precision = type.Precision,
						Scale     = type.Scale,
					});
				}
				else if (castFirstRowLiteralOnUnionAll && CurrentCount == 0 && castLiteral?.Invoke(Columns[i]) != false)
				{
					var literal          = StringBuilder.ToString(position, StringBuilder.Length - position);
					StringBuilder.Length = position;
					AddValueCasted(literal, type);
				}

				StringBuilder.Append(',');
			}

			StringBuilder.Length--;
		}

		/// <summary>
		/// PROTOTYPE: executes the batch straight from the builder's memory, with no <see cref="StringBuilder.ToString()"/>.
		/// A reused builder is a single chunk after its first reset, so this is normally zero-copy. Otherwise the
		/// chunks are copied into a pooled array that is returned once the provider has taken its copy.
		/// </summary>
		private void ExecuteFromBuilder(DataParameter[] parameters)
		{
			ReadOnlyMemory<char> single = default;
			var chunks = 0;

			foreach (var chunk in StringBuilder.GetChunks())
			{
				if (chunk.Length == 0)
					continue;

				single = chunk;
				chunks++;
			}

			char[]? rented = null;

			try
			{
				if (chunks > 1)
				{
					rented = System.Buffers.ArrayPool<char>.Shared.Rent(StringBuilder.Length);
					StringBuilder.CopyTo(0, rented.AsSpan(), StringBuilder.Length);
					single = rented.AsMemory(0, StringBuilder.Length);
				}

				new CommandInfo(DataConnection, string.Empty, parameters) { ProtoCommandTextMemory = single }.Execute();
			}
			finally
			{
				if (rented != null)
					System.Buffers.ArrayPool<char>.Shared.Return(rented);
			}
		}

		/// <summary>
		/// PROTOTYPE: async counterpart of <see cref="ExecuteFromBuilder"/>. The builder isn't touched until this completes,
		/// so its memory stays valid until the provider copies it in <c>SetCommandText</c>.
		/// </summary>
		private async Task ExecuteFromBuilderAsync(DataParameter[] parameters, CancellationToken cancellationToken)
		{
			var (memory, rented) = GetBuilderMemory();

			try
			{
				await new CommandInfo(DataConnection, string.Empty, parameters) { ProtoCommandTextMemory = memory }
					.ExecuteAsync(cancellationToken)
					.ConfigureAwait(false);
			}
			finally
			{
				if (rented != null)
					System.Buffers.ArrayPool<char>.Shared.Return(rented);
			}
		}

		/// <summary>
		/// PROTOTYPE: the builder's content as memory: its only chunk when it's contiguous (the normal case for a reused
		/// builder), otherwise a pooled copy the caller must return.
		/// </summary>
		private (ReadOnlyMemory<char> Memory, char[]? Rented) GetBuilderMemory()
		{
			ReadOnlyMemory<char> single = default;
			var chunks = 0;

			foreach (var chunk in StringBuilder.GetChunks())
			{
				if (chunk.Length == 0)
					continue;

				single = chunk;
				chunks++;
			}

			if (chunks <= 1)
				return (single, null);

			var rented = System.Buffers.ArrayPool<char>.Shared.Rent(StringBuilder.Length);
			StringBuilder.CopyTo(0, rented.AsSpan(), StringBuilder.Length);
			return (rented.AsMemory(0, StringBuilder.Length), rented);
		}

		private void AddValueCasted(string sql, DbDataType type)
		{
			StringBuilder.Append("CAST(");
			StringBuilder.Append(sql);
			StringBuilder.Append(" AS ");
			SqlBuilder.BuildDataType(StringBuilder, type);
			StringBuilder.Append(')');
		}

		/// <summary>
		/// PROTOTYPE: gives the builder back to <see cref="ProtoBuilderCache"/> once the copy is finished.
		/// </summary>
		public void ReleaseBuilder()
		{
			if (_builderReleased)
				return;

			_builderReleased = true;
			ProtoBuilderCache.Return(StringBuilder);
		}

		bool _builderReleased;

		bool _resetPending;

		// PROTOTYPE fix option A: with PROTO_L2D_LAZYRESET=1 the reset after a batch is deferred until another row is added,
		// so the final batch never shrinks the builder across chunks (which allocates a capacity-sized char[]).
		void ResetBuilder()
		{
			if (System.Data.Common.Proto.ProtoSwitches.Linq2DbLazyReset)
				_resetPending = true;
			else
				StringBuilder.Length = HeaderSize;
		}

		/// <summary>PROTOTYPE: runs a deferred reset; called before each row is appended.</summary>
		public void ResetIfPending()
		{
			if (_resetPending)
			{
				_resetPending        = false;
				StringBuilder.Length = HeaderSize;
			}
		}

		public bool Execute()
		{
			ResetIfPending(); // callers that execute without adding rows (Oracle array binding)

			StringBuilder.AppendLine();
			var parameters = Parameters.ToArray();

			if (System.Data.Common.Proto.ProtoSwitches.SpanCommandText && DataConnection.SupportsSpanCommandText)
				ExecuteFromBuilder(parameters);
			else
				DataConnection.Execute(StringBuilder.ToString(), parameters);

			if (Options.BulkCopyOptions.RowsCopiedCallback != null)
			{
				Options.BulkCopyOptions.RowsCopiedCallback(RowsCopied);

				if (RowsCopied.Abort)
					return false;
			}

			Parameters.Clear();
			ParameterIndex        = 0;
			CurrentCount          = 0;
			LastRowParameterIndex = 0;
			LastRowStringIndex    = HeaderSize;
			ResetBuilder();

			return true;
		}

		internal bool ExecuteCustom(Func<DataConnection, string, DataParameter[], int> customExecute)
		{
			ResetIfPending(); // callers that execute without adding rows (Oracle array binding)

			var commandSql = StringBuilder.AppendLine().ToString();
			var parameters = Parameters.ToArray();

			customExecute(DataConnection, commandSql, parameters);

			if (Options.BulkCopyOptions.RowsCopiedCallback != null)
			{
				Options.BulkCopyOptions.RowsCopiedCallback(RowsCopied);

				if (RowsCopied.Abort)
					return false;
			}

			Parameters.Clear();
			ParameterIndex        = 0;
			CurrentCount          = 0;
			LastRowParameterIndex = 0;
			LastRowStringIndex    = HeaderSize;
			ResetBuilder();

			return true;
		}

		public async Task<bool> ExecuteAsync(CancellationToken cancellationToken)
		{
			ResetIfPending(); // callers that execute without adding rows (Oracle array binding)

			StringBuilder.AppendLine();

			if (System.Data.Common.Proto.ProtoSwitches.SpanCommandText && DataConnection.SupportsSpanCommandText)
				await ExecuteFromBuilderAsync(Parameters.ToArray(), cancellationToken).ConfigureAwait(false);
			else
				await DataConnection.ExecuteAsync(StringBuilder.ToString(), cancellationToken, Parameters.ToArray())
					.ConfigureAwait(false);

			if (Options.BulkCopyOptions.RowsCopiedCallback != null)
			{
				Options.BulkCopyOptions.RowsCopiedCallback(RowsCopied);

				if (RowsCopied.Abort)
					return false;
			}

			Parameters.Clear();

			ParameterIndex        = 0;
			CurrentCount          = 0;
			LastRowParameterIndex = 0;
			LastRowStringIndex    = HeaderSize;
			ResetBuilder();

			return true;
		}
	}
}
