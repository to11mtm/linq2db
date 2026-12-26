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
		public readonly StringBuilder       StringBuilder = System.Data.Common.Proto.ProtoSwitches.PooledRender ? new (RowBufferSize) : new ();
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

		// PROTOTYPE (ownership transfer): value converters can only write to a StringBuilder, which can't give its memory away.
		// So StringBuilder holds just the most recent rows, and finished rows move on to _text, a pooled buffer that is
		// handed to the provider when the batch is complete. The batch text is never built twice. The previous row always
		// stays in StringBuilder, because the finish functions trim its end (a comma or " UNION ALL").
		const int RowBufferSize  = 16 * 1024;
		const int MoveRowsAt     = RowBufferSize / 2;

		readonly System.Data.Common.Proto.PooledTextBuilder _text = new ();
		string?                                             _header;

		/// <summary>PROTOTYPE: rows in the source if that's known up front, otherwise 0. Only used to size the buffer.</summary>
		internal int SourceRowCount;

		/// <summary>PROTOTYPE: length of the batch text so far, including the part that already moved to the pooled buffer.</summary>
		internal int TextLength => _text.Length + StringBuilder.Length;

		/// <summary>PROTOTYPE: called before a row is added. Moves the rows before the previous one to the pooled buffer.</summary>
		internal void BeginRow(int maxSqlLength)
		{
			var finished = LastRowStringIndex;

			if (System.Data.Common.Proto.ProtoSwitches.PooledRender && CurrentCount > 0 && finished >= MoveRowsAt)
			{
				if (_text.Length == 0)
				{
					_header ??= StringBuilder.ToString(0, HeaderSize);

					// Size the buffer from the rows so far. Without a known row count it doubles as needed.
					if (SourceRowCount > 0 && CurrentCount > 1)
					{
						var batchRows = Math.Min(BatchSize, SourceRowCount - RowsCopied.RowsCopied + CurrentCount);
						var estimate  = HeaderSize + (long)(finished - HeaderSize) / (CurrentCount - 1) * (batchRows + batchRows / 16 + 1);
						_text.EnsureCapacity((int)Math.Min(estimate, (long)maxSqlLength + RowBufferSize));
					}
				}

				_text.Append(StringBuilder, finished);
				StringBuilder.Remove(0, finished);
			}

			LastRowStringIndex = StringBuilder.Length;
		}

		/// <summary>PROTOTYPE: the batch text as pooled memory. Whoever gets it has to dispose it.</summary>
		(System.Buffers.IMemoryOwner<char> Owner, int Length) DetachText()
		{
			_text.EnsureCapacity(TextLength);
			_text.Append(StringBuilder, StringBuilder.Length);
			return _text.Detach();
		}

		/// <summary>PROTOTYPE: the batch text as a string, for commands that can't take ownership.</summary>
		string GetText()
		{
			if (_text.Length == 0)
				return StringBuilder.ToString();

			var (owner, length) = DetachText();
			using (owner)
				return owner.Memory.Span.Slice(0, length).ToString();
		}

		bool UseOwnedText => System.Data.Common.Proto.ProtoSwitches.OwnedCommandText && DataConnection.SupportsOwnedCommandText;

		CommandInfo CreateOwnedCommand(DataParameter[] parameters)
		{
			var (owner, length) = DetachText();
			return new CommandInfo(DataConnection, string.Empty, parameters) { ProtoOwnedText = owner, ProtoOwnedLength = length };
		}

		void ResetText()
		{
			if (_header != null)
				StringBuilder.Clear().Append(_header);
			else
				StringBuilder.Length = HeaderSize;

			if (System.Data.Common.Proto.ProtoSwitches.ReleaseAfterExecute)
				DataConnection.ReleaseCommandText();
		}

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

		private void AddValueCasted(string sql, DbDataType type)
		{
			StringBuilder.Append("CAST(");
			StringBuilder.Append(sql);
			StringBuilder.Append(" AS ");
			SqlBuilder.BuildDataType(StringBuilder, type);
			StringBuilder.Append(')');
		}

		public bool Execute()
		{
			StringBuilder.AppendLine();
			var parameters = Parameters.ToArray();

			if (UseOwnedText)
				CreateOwnedCommand(parameters).Execute();
			else
				DataConnection.Execute(GetText(), parameters);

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
			ResetText();

			return true;
		}

		internal bool ExecuteCustom(Func<DataConnection, string, DataParameter[], int> customExecute)
		{
			StringBuilder.AppendLine();
			var commandSql = GetText();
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
			ResetText();

			return true;
		}

		public async Task<bool> ExecuteAsync(CancellationToken cancellationToken)
		{
			StringBuilder.AppendLine();
			var parameters = Parameters.ToArray();

			if (UseOwnedText)
				await CreateOwnedCommand(parameters).ExecuteAsync(cancellationToken).ConfigureAwait(false);
			else
				await DataConnection.ExecuteAsync(GetText(), cancellationToken, parameters).ConfigureAwait(false);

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
			ResetText();

			return true;
		}
	}
}
