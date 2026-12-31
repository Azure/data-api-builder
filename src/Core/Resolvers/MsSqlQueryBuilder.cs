// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Models;
using Microsoft.Data.SqlClient;

namespace Azure.DataApiBuilder.Core.Resolvers
{
    /// <summary>
    /// Class for building MsSql queries.
    /// </summary>
    public class MsSqlQueryBuilder : BaseTSqlQueryBuilder, IQueryBuilder
    {
        private const string MSSQL_ESCAPE_CHAR = "\\";

        // Name of the column which stores the number of records with given PK. Used in Upsert queries.
        public const string COUNT_ROWS_WITH_GIVEN_PK = "cnt_rows_to_update";

        private static DbCommandBuilder _builder = new SqlCommandBuilder();

        /// <inheritdoc />
        public override string QuoteIdentifier(string ident)
        {
            return _builder.QuoteIdentifier(ident);
        }

        /// <inheritdoc />
        public string Build(SqlQueryStructure structure)
        {
            string dataIdent = QuoteIdentifier(SqlQueryStructure.DATA_IDENT);
            string fromSql = $"{QuoteIdentifier(structure.DatabaseObject.SchemaName)}.{QuoteIdentifier(structure.DatabaseObject.Name)} " +
                             $"AS {QuoteIdentifier($"{structure.SourceAlias}")}{Build(structure.Joins)}";

            fromSql += string.Join(
                    "",
                    structure.JoinQueries.Select(
                        x => $" OUTER APPLY ({Build(x.Value)}) AS {QuoteIdentifier(x.Key)}({dataIdent})"));

            string predicates = BuildPredicates(structure);

            string aggregations = BuildAggregationColumns(structure);

            StringBuilder query = new();

            query.Append($"SELECT TOP {structure.Limit()} {WrappedColumns(structure)} {aggregations}")
                .Append($" FROM {fromSql}")
                .Append($" WHERE {predicates}")
                .Append(BuildGroupBy(structure))
                .Append(BuildHaving(structure))
                .Append(BuildOrderBy(structure))
                .Append(BuildJsonPath(structure));

            return query.ToString();
        }

        /// <summary>
        /// Helper method to add ESCAPE clause to the LIKE clauses in the query.
        /// </summary>
        /// <param name="predicate"></param>
        /// <returns></returns>
        private static string AddEscapeToLikeClauses(string predicate)
        {
            const string escapeClause = $" ESCAPE '{MSSQL_ESCAPE_CHAR}'";
            // Regex to find LIKE clauses and append ESCAPE
            return Regex.Replace(predicate, @"(LIKE\s+@[\w\d]+)", $"$1{escapeClause}", RegexOptions.IgnoreCase);
        }

        /// <inheritdoc />
        public string Build(SqlInsertStructure structure)
        {
            SourceDefinition sourceDefinition = structure.GetUnderlyingSourceDefinition();
            bool isInsertDMLTriggerEnabled = sourceDefinition.IsInsertDMLTriggerEnabled;
            string tableName = $"{QuoteIdentifier(structure.DatabaseObject.SchemaName)}.{QuoteIdentifier(structure.DatabaseObject.Name)}";

            // Predicates by virtue of database policy for Create action.
            string dbPolicypredicates = JoinPredicateStrings(structure.GetDbPolicyForOperation(EntityActionOperation.Create));

            // Columns whose values are provided in the request body - to be inserted into the record.
            string insertColumns = Build(structure.InsertColumns);

            // Values to be inserted into the entity.
            string values = dbPolicypredicates.Equals(BASE_PREDICATE) ?
                $"VALUES ({string.Join(", ", structure.Values)});" : $"SELECT {insertColumns} FROM (VALUES({string.Join(", ", structure.Values)})) T({insertColumns}) WHERE {dbPolicypredicates};";

            // Final insert query to be executed against the database.
            StringBuilder insertQuery = new();
            if (!isInsertDMLTriggerEnabled)
            {
                if (!string.IsNullOrEmpty(insertColumns))
                {
                    // When there is no DML trigger enabled on the table for insert operation, we can use OUTPUT clause to return the data.
                    insertQuery.Append($"INSERT INTO {tableName} ({insertColumns}) OUTPUT " +
                        $"{MakeOutputColumns(structure.OutputColumns, OutputQualifier.Inserted.ToString(), sourceDefinition)} ");
                    insertQuery.Append(values);
                }
                else
                {
                    // DEFAULT VALUES has no WHERE clause, so the database policy must guard the statement.
                    if (!dbPolicypredicates.Equals(BASE_PREDICATE))
                    {
                        insertQuery.Append($"IF {dbPolicypredicates} ");
                    }

                    insertQuery.Append($"INSERT INTO {tableName} OUTPUT " +
                        $"{MakeOutputColumns(structure.OutputColumns, OutputQualifier.Inserted.ToString(), sourceDefinition)} DEFAULT VALUES");
                }
            }
            else
            {
                // When a DML trigger for INSERT operation is enabled on the table, it's a bit tricky to get the inserted data.
                // We need to insert the values for all the non-autogenerated PK columns into a temporary table.
                // Finally this temporary table will be used to do a subsequent select on the actual table where we would join the
                // actual table and the temporary table based on the values of the non-autogenerated PK columns.
                // If there is a column in the PK which is autogenerated, we cannot and will not insert it into the temporary table.
                // Hence in the select query, for the autogenerated PK field, an additional WHERE predicate is added to fetch the unique record
                // by extracting the value of the autogenerated PK field using the SCOPE_IDENTITY() method provided by Sql Server.
                // It is to be noted that MsSql supports only one IDENTITY/autogenerated column per table.

                string tempTableName = $"{QuoteIdentifier(structure.DatabaseObject.SchemaName)}.{QuoteIdentifier($"#{structure.DatabaseObject.Name}_T")}";
                (string autoGenPKColumn, List<string> nonAutoGenPKColumns) = GetSegregatedPKColumns(sourceDefinition);
                if (nonAutoGenPKColumns.Count > 0)
                {
                    // Create temporary table containing zero rows and all the non-autogenerated columns present in the PK.
                    // We need to create it only when there are non-autogenerated columns present in the PK as column names.
                    // Using a 'WHERE 0=1' predicate ensures that we are not requesting back (and inserting) any additional data and hence no additional resources are consumed.
                    string queryToCreateTempTable = $"SELECT {string.Join(", ", nonAutoGenPKColumns.Select(pk => $"{QuoteIdentifier(pk)}"))}" +
                        $" INTO {tempTableName} FROM {tableName} WHERE 0 = 1;";

                    // We need to output values of all the non-autogenerated columns in the PK into the temporary table.
                    string nonAutoGenPKsOutput = string.Join(", ", nonAutoGenPKColumns.Select(pk => $"{OutputQualifier.Inserted}.{QuoteIdentifier(pk)}"));

                    // Creation of temporary table followed by inserting data into actual table.
                    insertQuery.Append(queryToCreateTempTable);
                    insertQuery.Append($"INSERT INTO {tableName} ({insertColumns}) ");
                    insertQuery.Append($"OUTPUT {nonAutoGenPKsOutput} INTO {tempTableName} ");
                }
                else
                {
                    insertQuery.Append($"INSERT INTO {tableName} ({insertColumns}) ");
                }

                insertQuery.Append(values);

                // Build the subsequent select query to return the inserted data. By the time the subsequent select executes,
                // the trigger would have already executed and we get the data as it is present in the table.
                StringBuilder subsequentSelect = new($"SELECT {MakeOutputColumns(structure.OutputColumns, tableName, sourceDefinition)} FROM {tableName} ");

                if (nonAutoGenPKColumns.Count > 0)
                {
                    // We will perform inner join on the basis of all the non-autogenerated columns in the PK.
                    string joinPredicates = string.Join(
                        "AND ",
                        nonAutoGenPKColumns.Select(pk => $"{tableName}.{QuoteIdentifier(pk)} = {tempTableName}.{QuoteIdentifier(pk)}"));
                    subsequentSelect.Append($"INNER JOIN {tempTableName} ON {joinPredicates} ");
                }

                if (!string.IsNullOrEmpty(autoGenPKColumn))
                {
                    // If there is an autogenerated column in the PK, we will add an additional WHERE condition for it.
                    // Using SCOPE_IDENTITY() method provided by sql server,
                    // we can get the last generated value of the autogenerated column.
                    subsequentSelect.Append($"WHERE {tableName}.{QuoteIdentifier(autoGenPKColumn)} = SCOPE_IDENTITY()");
                }

                insertQuery.Append(subsequentSelect.ToString());

                // Since we created a temporary table, it will be dropped automatically as the session terminates.
                // So, we don't need to explicitly drop the temporary table.
                insertQuery.Append(";");

                /* An example final insert query with trigger would look something like:
                 * -- Creation of temporary table
                 * SELECT [nonautogen_id] INTO [dbo].[#table_T] FROM [dbo].[table] WHERE 0 = 1;
                 * -- Insertion of values into the actual table
                 * INSERT INTO [dbo].[table] ([field1], [field2], [field3]) OUTPUT Inserted.[nonautogen_id] INTO [dbo].[#table_T]
                 * -- Values to insert into the table.
                 * VALUES(@param1, @param2, @param3);
                 * -- Subsequent select query to get back data.
                 * SELECT [dbo].[table].[id] AS [id], [dbo].[table].[nonautogen_id] AS [nonautogen_id], [dbo].[table].[field1] AS [field1], [dbo].[table].[field2] AS [field2], [dbo].[table].[field3] AS [field3]
                 * FROM [dbo].[table]
                 * -- INNER JOIN for non-autogen PK field
                 * INNER JOIN [dbo].[#table_T] ON [dbo].[table].[nonautogen_id] = [dbo].[#table_T].[nonautogen_id]
                 * -- WHERE clause for autogen PK field
                 * WHERE [dbo].[table].[autogen_id] = SCOPE_IDENTITY();
                 */
            }

            return insertQuery.ToString();
        }

        /// <summary>
        /// Helper method to get the autogenerated column in the PK and the non-autogenerated ones seperately.
        /// </summary>
        /// <param name="sourceDefinition">Table definition.</param>
        private static (string, List<string>) GetSegregatedPKColumns(SourceDefinition sourceDefinition)
        {
            string autoGenPKColumn = string.Empty;
            List<string> nonAutoGenPKColumns = new();
            foreach (string primaryKey in sourceDefinition.PrimaryKey)
            {
                if (sourceDefinition.Columns[primaryKey].IsAutoGenerated)
                {
                    autoGenPKColumn = primaryKey;
                }
                else
                {
                    nonAutoGenPKColumns.Add(primaryKey);
                }
            }

            return (autoGenPKColumn, nonAutoGenPKColumns);
        }

        /// <inheritdoc />
        public string Build(SqlUpdateStructure structure)
        {
            SourceDefinition sourceDefinition = structure.GetUnderlyingSourceDefinition();
            bool isUpdateTriggerEnabled = sourceDefinition.IsUpdateDMLTriggerEnabled;
            string tableName = $"{QuoteIdentifier(structure.DatabaseObject.SchemaName)}.{QuoteIdentifier(structure.DatabaseObject.Name)}";
            string predicates = JoinPredicateStrings(
                                   structure.GetDbPolicyForOperation(EntityActionOperation.Update),
                                   Build(structure.Predicates));
            string columnsToBeReturned =
                MakeOutputColumns(structure.OutputColumns, isUpdateTriggerEnabled ? string.Empty : OutputQualifier.Inserted.ToString(), sourceDefinition);

            if (structure.UpdateOperations.Count == 0)
            {
                string columns = MakeOutputColumns(structure.OutputColumns, string.Empty, sourceDefinition);
                return $"SELECT {columns} FROM {tableName} WHERE {predicates};";
            }

            StringBuilder updateQuery = new($"UPDATE {tableName} SET {Build(structure.UpdateOperations, ", ")} ");

            // If a trigger is enabled on the entity, we cannot use OUTPUT clause to return the record.
            // In such a case, we will use a subsequent select query to get the record. By the time the subsequent select executes,
            // the trigger would have already executed and we get the data as it is present in the table.
            if (isUpdateTriggerEnabled)
            {
                updateQuery.Append($"WHERE {predicates};");
                updateQuery.Append($"SELECT {columnsToBeReturned} FROM {tableName} WHERE {predicates};");
                /* An example final update query on a table with update trigger enabled would look like:
                 *  UPDATE [dbo].[table] SET [dbo].[table].[field1] = @param3
                 *  -- predicate because of database policy
                 *  WHERE ([field3] != @param0) AND
                 *  -- predicates because of PK
                 *  [dbo].[table].[id] = @param1 AND [dbo].[table].[nonautogen_id] = @param2;
                 *  -- Subsequent select query.
                 *  SELECT [id] AS [id], [nonautogen_id] AS [nonautogen_id], [field1] AS [field1], [field2] AS [field2], [field3] AS [field3]
                 *  FROM [dbo].[table] WHERE ([field3] != @param0) AND [dbo].[table].[id] = @param1 AND [dbo].[table].[nonautogen_id] = @param2;
                 */
            }
            else
            {
                updateQuery.Append($"OUTPUT {columnsToBeReturned} WHERE {predicates};");
            }

            return updateQuery.ToString();
        }

        /// <inheritdoc />
        public string Build(SqlDeleteStructure structure)
        {
            string predicates = JoinPredicateStrings(
                       structure.GetDbPolicyForOperation(EntityActionOperation.Delete),
                       Build(structure.Predicates));

            return $"DELETE FROM {QuoteIdentifier(structure.DatabaseObject.SchemaName)}.{QuoteIdentifier(structure.DatabaseObject.Name)} " +
                    $"WHERE {predicates} ";
        }

        /// <inheritdoc />
        public string Build(SqlExecuteStructure structure)
        {
            return $"EXECUTE {QuoteIdentifier(structure.DatabaseObject.SchemaName)}.{QuoteIdentifier(structure.DatabaseObject.Name)} " +
                $"{BuildProcedureParameterList(structure.ProcedureParameters)}";
        }

        /// <inheritdoc />
        public string Build(SqlUpsertQueryStructure structure)
        {
            SourceDefinition sourceDefinition = structure.GetUnderlyingSourceDefinition();
            bool isUpdateTriggerEnabled = sourceDefinition.IsUpdateDMLTriggerEnabled;
            string tableName = $"{QuoteIdentifier(structure.DatabaseObject.SchemaName)}.{QuoteIdentifier(structure.DatabaseObject.Name)}";

            // Predicates by virtue of PK.
            string pkPredicates = JoinPredicateStrings(Build(structure.Predicates));

            // Predicates by virtue of PK + database policy.
            string updatePredicates = JoinPredicateStrings(pkPredicates, structure.GetDbPolicyForOperation(EntityActionOperation.Update));

            string columnsToBeReturned =
                MakeOutputColumns(structure.OutputColumns, isUpdateTriggerEnabled ? string.Empty : OutputQualifier.Inserted.ToString(), sourceDefinition);
            // Insert-capable upserts must serialize the existence decision with competing upserts for
            // the same key. UPDLOCK avoids lock-conversion deadlocks and HOLDLOCK retains the key-range
            // lock (including a missing-key range) through the ambient transaction. Update-only fallback
            // queries do not have an insert race and retain the existing locking behavior.
            string existenceCheckTable = structure.IsFallbackToUpdate
                ? tableName
                : $"{tableName} WITH (UPDLOCK, HOLDLOCK)";
            string queryToGetCountOfRecordWithPK = $"SELECT COUNT(*) as {COUNT_ROWS_WITH_GIVEN_PK} FROM {existenceCheckTable} WHERE {pkPredicates}";

            // Query to get the number of records with a given PK.
            string prefixQuery = $"DECLARE @ROWS_TO_UPDATE int;" +
                $"SET @ROWS_TO_UPDATE = ({queryToGetCountOfRecordWithPK}); " +
                $"{queryToGetCountOfRecordWithPK};";

            // Final query to be executed for the given PUT/PATCH operation.
            StringBuilder upsertQuery = new(prefixQuery);

            // Query to update record (if there exists one for given PK).
            StringBuilder updateQuery = new(
                $"IF @ROWS_TO_UPDATE = 1 " +
                $"BEGIN ");

            if (structure.UpdateOperations.Count == 0)
            {
                string columns = MakeOutputColumns(structure.OutputColumns, string.Empty, sourceDefinition);
                updateQuery.Append($"SELECT {columns} FROM {tableName} WHERE {updatePredicates};");
            }
            else if (isUpdateTriggerEnabled)
            {
                // If a trigger is enabled on the entity, we cannot use OUTPUT clause to return the record.
                // In such a case, we will use a subsequent select query to get the record. By the time the subsequent select executes,
                // the trigger would have already executed and we get the data as it is present in the table.
                updateQuery.Append($"UPDATE {tableName} SET {Build(structure.UpdateOperations, ", ")} WHERE {updatePredicates};");
                string subsequentSelect = $"SELECT {columnsToBeReturned} FROM {tableName} WHERE {updatePredicates};";
                updateQuery.Append(subsequentSelect);
            }
            else
            {
                updateQuery.Append($"UPDATE {tableName} SET {Build(structure.UpdateOperations, ", ")} OUTPUT {columnsToBeReturned} WHERE {updatePredicates};");
            }

            // End the IF block.
            updateQuery.Append("END ");

            // Append the update query to upsert query.
            upsertQuery.Append(updateQuery);
            if (!structure.IsFallbackToUpdate)
            {
                // Append the conditional to check if the insert query is to be executed or not.
                // Insert is only attempted when no record exists corresponding to given PK.
                upsertQuery.Append("ELSE BEGIN ");

                // Columns which are assigned some value in the PUT/PATCH request.
                string insertColumns = Build(structure.InsertColumns);

                // Predicates added by virtue of database policy for create operation.
                string createPredicates = JoinPredicateStrings(structure.GetDbPolicyForOperation(EntityActionOperation.Create));

                // Query to insert record (if there exists none for given PK).
                StringBuilder insertQuery = new($"INSERT INTO {tableName} ({insertColumns}) ");

                bool isInsertTriggerEnabled = sourceDefinition.IsInsertDMLTriggerEnabled;
                // We can only use OUTPUT clause to return inserted data when there is no trigger enabled on the entity.
                if (!isInsertTriggerEnabled)
                {
                    if (isUpdateTriggerEnabled)
                    {
                        // This is just an optimisation. If update trigger is enabled, then this build method had created
                        // columnsToBeReturned without the Inserted prefix.
                        columnsToBeReturned = MakeOutputColumns(structure.OutputColumns, OutputQualifier.Inserted.ToString(), sourceDefinition);
                    }

                    insertQuery.Append($"OUTPUT {columnsToBeReturned}");
                }
                // If an insert trigger is enabled but there was no update trigger enabled,
                // we need to generate columnsToBeReturned without the 'Inserted' prefix on each column.
                else if (!isUpdateTriggerEnabled)
                {
                    // This is again just an optimisation. If update trigger was enabled, then the columnsToBeReturned would
                    // have already been created without any prefix.
                    columnsToBeReturned = MakeOutputColumns(structure.OutputColumns, string.Empty, sourceDefinition);
                }

                // Query to fetch the column values to be inserted into the entity.
                string fetchColumnValuesQuery = BASE_PREDICATE.Equals(createPredicates) ?
                    $"VALUES({string.Join(", ", structure.Values)});" :
                    $"SELECT {insertColumns} FROM (VALUES({string.Join(", ", structure.Values)})) T({insertColumns}) WHERE {createPredicates};";

                // Append the values to be inserted to the insertQuery.
                insertQuery.Append(fetchColumnValuesQuery);

                if (isInsertTriggerEnabled)
                {
                    // Since a trigger is enabled, a subsequent select query is to be executed to get the inserted record.
                    // By the time the subsequent select executes, the trigger would have already executed and we get the data as it is present in the table.
                    string subsequentSelect = $"SELECT {columnsToBeReturned} from {tableName} WHERE {pkPredicates};";
                    insertQuery.Append(subsequentSelect);
                }

                // Append the insert query to the upsert query.
                upsertQuery.Append(insertQuery.ToString());

                // End the ELSE block.
                upsertQuery.Append("END");
            }
            /* An example final upsert query on a table with update/insert triggers enabled would look like:
             * DECLARE @ROWS_TO_UPDATE int;
             * SET @ROWS_TO_UPDATE = (SELECT COUNT(*) as cnt_rows_to_update FROM [dbo].[table] WHERE [dbo].[table].[pkField1] = @param0 AND [dbo].[table].[pkField2] = @param1);
             * SELECT COUNT(*) as cnt_rows_to_update FROM [dbo].[table] WHERE [dbo].[table].[pkField1] = @param0 AND [dbo].[table].[pkField2] = @param1;
             * IF @ROWS_TO_UPDATE = 1
             * BEGIN UPDATE [dbo].[table]
             * SET [dbo].[table].[field3] = @param2, [dbo].[table].[field4] = @param3
             * WHERE [dbo].[table].[pkField1] = @param0 AND [dbo].[table].[pkField2] = @param1;
             * -- Subsequent select query.
             * SELECT [pkField1] AS [pkField1], [pkField2] AS [pkField2], [field3] AS [field3], [field4] AS [field4] FROM [dbo].[table]
             * WHERE [dbo].[table].[pkField1] = @param0 AND [dbo].[table].[pkField2] = @param1;
             * END
             * ELSE BEGIN
             * INSERT INTO [dbo].[table] ([pkField1], [pkField2], [field3]) VALUES(@param0, @param1, @param2);
             * -- Subsequent select query.
             * SELECT [pkField1] AS [pkField1], [pkField2] AS [pkField2], [field3] AS [field3], [field4] AS [field4] from [dbo].[table]
             * WHERE [dbo].[table].[pkField1] = @param0 AND [dbo].[table].[pkField2] = @param1;
             * END
             */

            return upsertQuery.ToString();
        }

        /// <summary>
        /// Labels with which columns can be marked in the OUTPUT clause
        /// </summary>
        private enum OutputQualifier { Inserted, Deleted };

        /// <summary>
        /// Adds qualifiers (inserted or deleted) to output columns in OUTPUT clause
        /// and joins them with commas. e.g. for outputcolumns [C1, C2, C3] and output
        /// qualifier Inserted return
        /// Inserted.ColumnName1 AS {Label1}, Inserted.ColumnName2 AS {Label2},
        /// Inserted.ColumnName3 AS {Label3}
        /// xml columns are wrapped as CAST(Inserted.ColumnName AS NVARCHAR(MAX)) AS {Label}.
        /// </summary>
        private string MakeOutputColumns(List<LabelledColumn> columns, string columnPrefix, SourceDefinition sourceDefinition)
        {
            return string.Join(", ", columns.Select(column =>
            {
                if (sourceDefinition.Columns.TryGetValue(column.ColumnName, out ColumnDefinition? definition)
                    && definition.SqlDbType == SqlDbType.Xml)
                {
                    return $"CAST({QualifyColumn(column, columnPrefix)} AS NVARCHAR(MAX)) AS {QuoteIdentifier(column.Label)}";
                }

                return Build(column, columnPrefix);
            }));
        }

        /// <summary>
        /// Build a labelled column as a column and attach
        /// ... AS {Label} to it
        /// </summary>
        private string Build(LabelledColumn column, string columnPrefix)
        {
            return $"{QualifyColumn(column, columnPrefix)} AS {QuoteIdentifier(column.Label)}";
        }

        private string QualifyColumn(LabelledColumn column, string columnPrefix)
        {
            return string.IsNullOrEmpty(columnPrefix)
                ? QuoteIdentifier(column.ColumnName)
                : $"{columnPrefix}.{QuoteIdentifier(column.ColumnName)}";
        }

        /// <summary>
        /// Add a JSON_QUERY wrapper on the column
        /// </summary>
        private string WrapSubqueryColumn(LabelledColumn column, SqlQueryStructure subquery)
        {
            string builtColumn = Build(column as Column);
            if (subquery.IsListQuery)
            {
                return $"JSON_QUERY (COALESCE({builtColumn}, '[]'))";
            }

            return $"JSON_QUERY ({builtColumn})";
        }

        /// <summary>
        /// Build columns and wrap columns which represent join subqueries
        /// </summary>
        private string WrappedColumns(SqlQueryStructure structure)
        {
            return string.Join(", ",
                structure.Columns.Select(
                    c => structure.IsSubqueryColumn(c) ?
                        WrapSubqueryColumn(c, structure.JoinQueries[c.TableAlias!]) + $" AS {QuoteIdentifier(c.Label)}" :
                        BuildResultColumn(c, structure)
            ));
        }

        /// <summary>
        /// Builds a top-level (non-subquery) result column.
        /// A SQL Server native <c>json</c> column is cast to NVARCHAR(MAX) so that the trailing
        /// FOR JSON PATH clause emits it as an escaped JSON string instead of inlining it as a nested
        /// JSON value. DAB treats a json column as a normal string, so its raw JSON text must
        /// round-trip as a string at the REST/GraphQL boundary.
        /// </summary>
        private string BuildResultColumn(LabelledColumn column, SqlQueryStructure structure)
        {
            if (IsJsonColumn(column, structure))
            {
                return $"CAST({Build(column as Column)} AS NVARCHAR(MAX)) AS {QuoteIdentifier(column.Label)}";
            }

            return Build(column);
        }

        /// <summary>
        /// Returns true when the given column is backed by a SQL Server native <c>json</c> column.
        /// </summary>
        private static bool IsJsonColumn(LabelledColumn column, SqlQueryStructure structure)
        {
            return structure.GetUnderlyingSourceDefinition().Columns.TryGetValue(column.ColumnName, out ColumnDefinition? columnDefinition)
                && columnDefinition.SqlDbType == SqlDbType.Json;
        }

        /// <summary>
        /// Builds the parameter list for the stored procedure execute call
        /// paramKeys are the user-generated procedure parameter names
        /// paramValues are the auto-generated, parameterized values (@param0, @param1..)
        /// </summary>
        private static string BuildProcedureParameterList(Dictionary<string, object> procedureParameters)
        {
            StringBuilder sb = new();
            foreach ((string paramKey, object paramValue) in procedureParameters)
            {
                sb.Append($"@{paramKey} = {paramValue}, ");
            }

            string parameterList = sb.ToString();
            // If at least one parameter added, remove trailing comma and space, else return empty string
            return parameterList.Length > 0 ? parameterList[..^2] : parameterList;
        }

        /// <summary>
        /// Builds the query to fetch result set details of stored-procedure.
        /// result_field_name is the name of the result column.
        /// result_type contains the sql type, i.e char,int,varchar. Using TYPE_NAME method
        /// allows us to get the type without size constraints. example: TYPE_NAME for both
        /// varchar(100) and varchar(max) would be varchar.
        /// is_nullable is a boolean value to know if the result column is nullable or not.
        /// </summary>
        public string BuildStoredProcedureResultDetailsQuery(string databaseObjectName)
        {
            // The system type name column is aliased while the other columns are not to ensure
            // names are consistent across different sql implementations as all go through same deserialization logic
            string query = "SELECT " +
                            $"{STOREDPROC_COLUMN_NAME}, TYPE_NAME(system_type_id) as {STOREDPROC_COLUMN_SYSTEMTYPENAME}, {STOREDPROC_COLUMN_ISNULLABLE} " +
                            "FROM " +
                            "sys.dm_exec_describe_first_result_set_for_object (" +
                            $"OBJECT_ID('{databaseObjectName}'), 0) " +
                            "WHERE is_hidden is not NULL AND is_hidden = 0";
            return query;
        }

        /// <summary>
        /// Builds the query to get all the read-only columns in an MsSql table.
        /// For MsSql, the columns:
        /// 1. That have data_type of 'timestamp', or
        /// 2. are computed based on other columns,
        /// are considered as read only columns. The query combines both the types of read-only columns and returns the list.
        /// </summary>
        /// <param name="schemaParamName">Param name of the schema.</param>
        /// <param name="tableParamName">Param name of the table.</param>
        /// <returns></returns>
        public string BuildQueryToGetReadOnlyColumns(string schemaParamName, string tableParamName)
        {
            // For 'timestamp' columns sc.is_computed = 0.
            string query = "SELECT ifsc.COLUMN_NAME from sys.columns as sc INNER JOIN INFORMATION_SCHEMA.COLUMNS as ifsc " +
                "ON (sc.is_computed = 1 or ifsc.DATA_TYPE = 'timestamp') " +
                $"AND sc.object_id = object_id({schemaParamName}+'.'+{tableParamName}) AND ifsc.TABLE_SCHEMA = {schemaParamName} " +
                $"AND ifsc.TABLE_NAME = {tableParamName} AND ifsc.COLUMN_NAME = sc.name;";

            return query;
        }

        /// <inheritdoc/>
        public string BuildFetchEnabledTriggersQuery()
        {
            string query = "SELECT STE.type_desc FROM sys.triggers ST inner join sys.trigger_events STE " +
                "On ST.object_id = STE.object_id AND ST.parent_id = object_id(@param0 + '.' + @param1) WHERE ST.is_disabled = 0;";

            return query;
        }

        public string QuoteTableNameAsDBConnectionParam(string param)
        {
            // Table names in MSSQL should not be quoted when used as DB Connection Params.
            return param;
        }

        protected override string BuildPredicates(SqlQueryStructure structure)
        {
            string predicates;
            if (structure.IsMultipleCreateOperation)
            {
                predicates = JoinPredicateStrings(
                                    structure.GetDbPolicyForOperation(EntityActionOperation.Read),
                                    structure.FilterPredicates,
                                    Build(structure.Predicates, " OR ", isMultipleCreateOperation: true),
                                    Build(structure.PaginationMetadata.PaginationPredicate));
            }
            else
            {
                predicates = JoinPredicateStrings(
                                    structure.GetDbPolicyForOperation(EntityActionOperation.Read),
                                    structure.FilterPredicates,
                                    Build(structure.Predicates),
                                    Build(structure.PaginationMetadata.PaginationPredicate));
            }

            // we add '\' character to escape the special characters in the string, but if special characters are needed to be searched
            // as literal characters we need to escape the '\' character itself. Since we add `\` only for LIKE, so we search if the query
            // contains LIKE and add the ESCAPE clause accordingly.
            return AddEscapeToLikeClauses(predicates);
        }

        /// <summary>
        /// Builds the query used to get the list of tables with the SQL LIKE
        /// syntax that will be transformed into entities.
        /// NOTE: Currently this query only returns Tables, support for Views will come later.
        /// </summary>
        /// <param name="include">Pattern for tables that will be included.</param>
        /// <param name="exclude">Pattern for tables that will be excluded.</param>
        /// <param name="namePattern">Pattern for naming the entities.</param>
        public string BuildGetAutoentitiesQuery()
        {
            string query = @$"
                DECLARE @exclude_invalid_types BIT = 1;

                SET NOCOUNT ON;

                WITH
                {IncludeAndExcludeSplitQuery(true)},
                {IncludeAndExcludeSplitQuery(false)},
                all_tables AS
                (
                    SELECT
                        s.name AS schema_name,
                        t.name AS object_name,
                        s.name + N'.' + t.name AS full_name,
                        N'table' AS object_type,
                        t.object_id
                    FROM sys.tables AS t
                    JOIN sys.schemas AS s
                        ON t.schema_id = s.schema_id
                    WHERE EXISTS
                    (
                        SELECT 1
                        FROM sys.key_constraints AS kc
                        WHERE kc.parent_object_id = t.object_id
                            AND kc.type = 'PK'
                    )
                ),
                eligible_tables AS
                (
                    SELECT
                        o.schema_name,
                        o.object_name,
                        o.full_name,
                        o.object_type,
                        o.object_id,
                        CASE
                            WHEN so.is_ms_shipped = 1 THEN 1
                            WHEN o.schema_name IN (N'sys', N'INFORMATION_SCHEMA') THEN 1
                            WHEN o.object_name IN
                            (
                                N'__EFMigrationsHistory',
                                N'__MigrationHistory',
                                N'__FlywayHistory',
                                N'sysdiagrams'
                            ) THEN 1
                            WHEN o.object_name LIKE N'service_broker_%' THEN 1
                            WHEN o.object_name LIKE N'queue_messages_%' THEN 1
                            WHEN o.object_name LIKE N'MSmerge_%' THEN 1
                            WHEN o.object_name LIKE N'MSreplication_%' THEN 1
                            WHEN o.object_name LIKE N'FileTableUpdates$%' THEN 1
                            WHEN o.object_name LIKE N'graph_%' THEN 1
                            WHEN EXISTS
                            (
                                SELECT 1
                                FROM sys.tables AS t
                                WHERE t.object_id = o.object_id
                                    AND
                                    (
                                        t.is_tracked_by_cdc = 1
                                        OR t.temporal_type > 0
                                        OR t.is_filetable = 1
                                        OR t.is_memory_optimized = 1
                                    )
                            ) THEN 1
                            ELSE 0
                        END AS is_system_object
                    FROM all_tables AS o
                    JOIN sys.objects AS so
                        ON so.object_id = o.object_id
                ),
                tables_with_invalid_types AS
                (
                    SELECT c.object_id
                    FROM sys.columns AS c
                    JOIN sys.types AS ty
                        ON c.user_type_id = ty.user_type_id
                    WHERE ty.name IN (N'sql_variant', N'rowversion')
                        -- Columns of CLR types such as geometry are skipped, which only fails when they are in the primary key.
                        OR
                        (
                            ty.is_assembly_type = 1
                            AND EXISTS
                            (
                                SELECT 1
                                FROM sys.index_columns AS ic
                                JOIN sys.indexes AS i
                                    ON i.object_id = ic.object_id
                                    AND i.index_id = ic.index_id
                                WHERE ic.object_id = c.object_id
                                    AND ic.column_id = c.column_id
                                    AND i.is_primary_key = 1
                            )
                        )
                )
                SELECT
                    a.schema_name AS [schema],
                    a.object_name AS [object],
                    CASE
                        WHEN LTRIM(RTRIM(ISNULL(@name_pattern, N''))) = N'' THEN a.object_name
                        ELSE REPLACE(
                                    REPLACE(@name_pattern, N'{{schema}}', a.schema_name),
                                    N'{{object}}', a.object_name
                                )
                    END AS entity_name,
                    CASE
                        WHEN a.object_id IN (SELECT object_id FROM tables_with_invalid_types) THEN 1
                        ELSE 0
                    END AS contains_invalid_types
                FROM eligible_tables AS a
                WHERE
                    a.is_system_object = 0
                    AND
                    (
                        NOT EXISTS (SELECT 1 FROM exclude_patterns)
                        OR NOT EXISTS
                        (
                            SELECT 1
                            FROM exclude_patterns AS ep
                            WHERE a.full_name LIKE ep.pattern COLLATE DATABASE_DEFAULT ESCAPE '\'
                        )
                    )
                    AND
                    (
                        NOT EXISTS (SELECT 1 FROM include_patterns)
                        OR EXISTS
                        (
                            SELECT 1
                            FROM include_patterns AS ip
                            WHERE a.full_name LIKE ip.pattern COLLATE DATABASE_DEFAULT ESCAPE '\'
                        )
                    )
                    AND
                    (
                        @exclude_invalid_types = 0
                        OR a.object_id NOT IN (SELECT object_id FROM tables_with_invalid_types)
                    )
                ORDER BY
                    a.schema_name,
                    a.object_name;";

            return query;
        }

        /// <summary>
        /// Generates a SQL query segment for splitting include or exclude patterns.
        /// </summary>
        /// <param name="isInclude">Indicates whether to generate the include or exclude pattern query.</param>
        /// <returns>An SQL query segment as a string.</returns>
        public static string IncludeAndExcludeSplitQuery(bool isInclude)
        {
            string pattern = isInclude ? "include" : "exclude";

            string query = $@"
                {pattern}_patterns AS
                (
                    SELECT LTRIM(RTRIM(value)) AS pattern
                    FROM STRING_SPLIT(ISNULL(@{pattern}_pattern, N''), N',')
                    WHERE LTRIM(RTRIM(value)) <> N''
                )";

            return query;
        }
    }
}
