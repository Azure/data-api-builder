using System.Data;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Models;

namespace Azure.DataApiBuilder.Core.Resolvers
{
    /// <summary>
    /// Base query builder class for T-SQL engine
    /// Can be used by dwsql and mssql
    /// </summary>
    public abstract class BaseTSqlQueryBuilder : BaseSqlQueryBuilder
    {
        protected const string FOR_JSON_SUFFIX = " FOR JSON PATH, INCLUDE_NULL_VALUES";
        protected const string WITHOUT_ARRAY_WRAPPER_SUFFIX = "WITHOUT_ARRAY_WRAPPER";

        /// <summary>
        /// Build the Json Path query needed to append to the main query
        /// </summary>
        /// <param name="structure">Sql query structure to build query on</param>
        /// <returns>SQL query with JSON PATH format</returns>
        protected virtual string BuildJsonPath(SqlQueryStructure structure)
        {
            string query = string.Empty;
            query += FOR_JSON_SUFFIX;
            if (!structure.IsListQuery)
            {
                query += "," + WITHOUT_ARRAY_WRAPPER_SUFFIX;
            }

            return query;
        }

        /// <summary>
        /// Build the predicates query needed to append to the main query
        /// </summary>
        /// <param name="structure">Sql query structure to build query on</param>
        /// <returns>SQL query with predicates</returns>
        protected virtual string BuildPredicates(SqlQueryStructure structure)
        {
            return BuildReadPredicates(
                          structure,
                          structure.FilterPredicates,
                          Build(structure.PaginationMetadata.PaginationPredicate));
        }

        /// <summary>
        /// Builds the SELECT 1 query used by EXISTS clauses, applying the same
        /// database policy evaluation order as other read queries.
        /// </summary>
        public override string Build(BaseSqlQueryStructure structure)
        {
            return $"SELECT 1 " +
                   $"FROM {QuoteIdentifier(structure.DatabaseObject.SchemaName)}.{QuoteIdentifier(structure.DatabaseObject.Name)} " +
                   $"AS {QuoteIdentifier(structure.SourceAlias)}{BuildReadJoins(structure)} " +
                   $"WHERE {BuildReadPredicates(structure, filterPredicates: null, paginationPredicate: null)}";
        }

        /// <summary>
        /// Builds the joins of a read query. A join condition is evaluated like any other predicate, so one
        /// which compares an expression column of this source is also nested after the read database policy.
        /// </summary>
        protected string BuildReadJoins(BaseSqlQueryStructure structure)
        {
            if (!TryGetPolicyToEvaluateFirst(structure, out string dbPolicy, out bool isView))
            {
                return Build(structure.Joins);
            }

            return string.Concat(structure.Joins.Select(join =>
            {
                ILookup<bool, Predicate> predicates = join.Predicates.ToLookup(predicate => IsKeyLookup(structure, isView, predicate));

                if (!predicates[false].Any())
                {
                    return Build(join);
                }

                string condition = JoinPredicateStrings(
                    Build(predicates[true].ToList()),
                    EvaluateAfterPolicy(dbPolicy, Build(predicates[false].ToList())));

                return $" INNER JOIN {QuoteIdentifier(join.DbObject.SchemaName)}.{QuoteIdentifier(join.DbObject.Name)} " +
                       $"AS {QuoteIdentifier(join.TableAlias)} ON {condition}";
            }));
        }

        /// <summary>
        /// Combines the read database policy with the other predicates of a query.
        /// SQL Server does not guarantee the evaluation order of AND-ed predicates, so a server-side
        /// expression (computed or view column) used by a request predicate can be evaluated, and fail,
        /// for rows the policy excludes. For such sources, request predicates are nested in a CASE so
        /// that the policy is evaluated first. Join and primary key lookups stay outside it to remain sargable.
        /// </summary>
        protected string BuildReadPredicates(BaseSqlQueryStructure structure, string? filterPredicates, string? paginationPredicate)
        {
            if (!TryGetPolicyToEvaluateFirst(structure, out string dbPolicy, out bool isView))
            {
                return JoinPredicateStrings(dbPolicy, filterPredicates, Build(structure.Predicates), paginationPredicate);
            }

            ILookup<bool, Predicate> predicates = structure.Predicates.ToLookup(predicate => IsKeyLookup(structure, isView, predicate));
            string keyPredicates = Build(predicates[true].ToList());
            string requestPredicates = JoinPredicateStrings(filterPredicates, Build(predicates[false].ToList()), paginationPredicate);

            if (requestPredicates == BASE_PREDICATE)
            {
                return JoinPredicateStrings(dbPolicy, keyPredicates);
            }

            return JoinPredicateStrings(dbPolicy, keyPredicates, EvaluateAfterPolicy(dbPolicy, requestPredicates));
        }

        private static string EvaluateAfterPolicy(string dbPolicy, string predicates)
        {
            return $"CASE WHEN {dbPolicy} THEN CASE WHEN {predicates} THEN 1 ELSE 0 END ELSE 0 END = 1";
        }

        /// <summary>
        /// Whether the source has a read database policy and columns which could fail to be evaluated.
        /// </summary>
        private static bool TryGetPolicyToEvaluateFirst(BaseSqlQueryStructure structure, out string dbPolicy, out bool isView)
        {
            dbPolicy = structure.GetDbPolicyForOperation(EntityActionOperation.Read) ?? string.Empty;
            isView = false;

            if (string.IsNullOrEmpty(dbPolicy))
            {
                return false;
            }

            // GraphQL structures hold a placeholder DatabaseObject which always reports a table.
            isView = structure.MetadataProvider.EntityToDatabaseObject.TryGetValue(structure.EntityName, out DatabaseObject? databaseObject)
                && databaseObject.SourceType is EntitySourceType.View;

            return isView || structure.GetUnderlyingSourceDefinition().Columns.Values.Any(IsExpressionColumn);
        }

        /// <summary>
        /// Columns computed by the server, which can raise errors while being evaluated.
        /// </summary>
        private static bool IsExpressionColumn(ColumnDefinition column)
        {
            return column.IsReadOnly && !column.IsAutoGenerated && column.SqlDbType is not SqlDbType.Timestamp;
        }

        /// <summary>
        /// Whether the predicate is a join or primary key comparison that evaluates no expression of this source.
        /// </summary>
        private static bool IsKeyLookup(BaseSqlQueryStructure structure, bool isView, Predicate predicate)
        {
            Column? left = predicate.Left?.AsColumn();

            if (predicate.Op is not PredicateOperation.Equal || left is null)
            {
                return false;
            }

            Column? right = predicate.Right.AsColumn();

            if (right is not null)
            {
                return IsSafeToCompare(left) && IsSafeToCompare(right);
            }

            return predicate.Right.AsString() is not null
                && structure.PrimaryKey().Contains(left.ColumnName)
                && IsSafeToCompare(left);

            // Columns of another source (parent or linking table) don't read rows of this source.
            bool IsSafeToCompare(Column column) =>
                (!string.IsNullOrEmpty(column.TableAlias) && column.TableAlias != structure.SourceAlias)
                || (!isView
                    && structure.GetUnderlyingSourceDefinition().Columns.TryGetValue(column.ColumnName, out ColumnDefinition? definition)
                    && !IsExpressionColumn(definition));
        }
    }
}
