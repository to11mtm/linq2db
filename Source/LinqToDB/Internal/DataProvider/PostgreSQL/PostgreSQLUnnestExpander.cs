using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;

using LinqToDB.DataProvider.PostgreSQL;
using LinqToDB.Expressions;
using LinqToDB.Internal.Common;
using LinqToDB.Internal.Expressions;
using LinqToDB.Internal.Reflection;
using LinqToDB.Mapping;

namespace LinqToDB.Internal.DataProvider.PostgreSQL
{
	/// <summary>
	/// Expands <see cref="PostgreSQLExtensions.Unnest{TResult}(IDataContext, Expression{Func{PostgreSQLExtensions.IUnnestColumns, TResult}})"/>
	/// into <c>FromSql&lt;TResult&gt;($"UNNEST({a0}, {a1}, ...) {alias}(c0, c1, ...)").Select(r => shape)</c>.
	/// The arrays stay expressions, so they become parameters and may reference outer query sources.
	/// </summary>
	static class PostgreSQLUnnestExpander
	{
		static readonly MethodInfo _unnestMethod     = MemberHelper.MethodOfGeneric<IDataContext>(dc => dc.Unnest(u => 0));
		static readonly MethodInfo _ofMethod         = MemberHelper.MethodOfGeneric<PostgreSQLExtensions.IUnnestColumns>(u => u.Of<int>(null!));
		static readonly MethodInfo _ordinalityMethod = MemberHelper.MethodOf<PostgreSQLExtensions.IUnnestColumns>(u => u.Ordinality());
		static readonly MethodInfo _aliasExprMethod  = MemberHelper.MethodOf(() => Sql.AliasExpr());

		public static bool IsUnnestCall(MethodCallExpression node)
		{
			return node.Method.DeclaringType == typeof(PostgreSQLExtensions)
				&& node.Method.IsGenericMethod
				&& node.Method.GetGenericMethodDefinition() == _unnestMethod;
		}

		public static Expression Expand(MethodCallExpression node, LambdaExpression shape, EntityDescriptor entityDescriptor)
		{
			var resultType = shape.ReturnType;
			var columns    = shape.Parameters[0];

			var members = shape.Body switch
			{
				MemberInitExpression { NewExpression.Arguments.Count: 0 } init when init.Bindings.All(b => b is MemberAssignment)
					=> init.Bindings.Select(b => (b.Member, ((MemberAssignment)b).Expression)).ToList(),
				NewExpression { Members: { } newMembers } create
					=> newMembers.Select((m, i) => (Member: GetProperty(resultType, m), Expression: create.Arguments[i])).ToList(),
				_ => throw new LinqToDBException(
					"Unnest shape must be an object initializer ('new T { A = u.Of(a), ... }') or an anonymous type ('new { A = u.Of(a), ... }')."),
			};

			var arguments  = new List<Expression>();
			var aliases    = new List<string>();
			var ordinality = default(string);

			foreach (var (member, value) in members)
			{
				if (value.UnwrapConvert() is not MethodCallExpression call || call.Object != columns)
					throw new LinqToDBException($"Unnest shape member '{member.Name}' must be assigned 'u.Of(array)' or 'u.Ordinality()'.");

				var column = entityDescriptor.Columns.FirstOrDefault(c => string.Equals(c.MemberName, member.Name, StringComparison.Ordinal))
					?? throw new LinqToDBException($"Unnest shape member '{member.Name}' is not a mapped column of '{resultType}'.");

				var columnName = QuoteName(column.ColumnName);

				if (call.Method.IsGenericMethod && call.Method.GetGenericMethodDefinition() == _ofMethod)
				{
					var array = call.Arguments[0];

					if (array.Find(columns) != null)
						throw new LinqToDBException($"Unnest shape member '{member.Name}': the array cannot reference the shape parameter.");

					arguments.Add(array);
					aliases  .Add(columnName);
				}
				else if (call.Method == _ordinalityMethod)
				{
					if (ordinality != null)
						throw new LinqToDBException("Unnest shape can use 'u.Ordinality()' only once.");

					ordinality = columnName;
				}
				else
					throw new LinqToDBException($"Unnest shape member '{member.Name}' must be assigned 'u.Of(array)' or 'u.Ordinality()'.");
			}

			if (arguments.Count == 0)
				throw new LinqToDBException("Unnest shape must contain at least one 'u.Of(array)'.");

			// ordinality is always the last UNNEST output column
			if (ordinality != null)
				aliases.Add(ordinality);

			var format = new StringBuilder("UNNEST(");

			for (var i = 0; i < arguments.Count; i++)
			{
				if (i > 0)
					format.Append(", ");
				format.Append('{').Append(i.ToString(CultureInfo.InvariantCulture)).Append('}');
			}

			format.Append(')');

			if (ordinality != null)
				format.Append(" WITH ORDINALITY");

			format
				.Append(" {").Append(arguments.Count.ToString(CultureInfo.InvariantCulture)).Append("}(")
				.AppendJoin(", ", aliases.ToArray())
				.Append(')');

			arguments.Add(Expression.Call(_aliasExprMethod));

			var fromSql = Expression.Call(
				Methods.LinqToDB.FromSqlFormattable.MakeGenericMethod(resultType),
				node.Arguments[0],
				FormattableStringHelper.CreateExpression(
					format.ToString(),
					Expression.NewArrayInit(typeof(object), arguments.Select(a => Expression.Convert(a, typeof(object))))));

			// project only the assigned columns, through the original constructor/initializer
			var row = Expression.Parameter(resultType, "r");

			Expression body = shape.Body switch
			{
				MemberInitExpression init => init.Update(init.NewExpression,
					members.Select(m => (MemberBinding)Expression.Bind(m.Member, Expression.MakeMemberAccess(row, m.Member)))),
				NewExpression create      => create.Update(
					members.Select((m, i) => (Expression)Expression.MakeMemberAccess(row, m.Member))),
				_                         => throw new InvalidOperationException(),
			};

			return Expression.Call(
				Methods.Queryable.Select.MakeGenericMethod(resultType, resultType),
				fromSql,
				Expression.Quote(Expression.Lambda(body, row)));
		}

		// anonymous type constructors may report getters instead of properties
		static MemberInfo GetProperty(Type type, MemberInfo member)
		{
			if (member is MethodInfo getter && getter.Name.StartsWith("get_", StringComparison.Ordinal))
				return type.GetProperty(getter.Name.Substring(4))!;

			return member;
		}

		static string QuoteName(string name)
		{
			// escape braces too: the name lands in a composite format string
			return "\"" + name
				.Replace("\"", "\"\"", StringComparison.Ordinal)
				.Replace("{",  "{{",   StringComparison.Ordinal)
				.Replace("}",  "}}",   StringComparison.Ordinal) + "\"";
		}
	}
}
