using System.Data;
using System.Data.Common;
using System.Text;

namespace Workable.SqlServer;

internal static class SqlPersistenceCommand
{
    internal const string RequiredDmlSetOptions = """
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;

""";

    // Compile the parameterized batch after the required SET options take effect.
    // In a single scope SQL Server can recompile every statement on every call.
    internal static DbCommand WithDmlOptions(this DbCommand command)
    {
        var declarations = new StringBuilder();
        var arguments = new StringBuilder();
        foreach (DbParameter parameter in command.Parameters)
        {
            // Names come from the store's command definitions. Values stay bound.
            var name = parameter.ParameterName;
            var type = parameter.DbType switch
            {
                DbType.Boolean => "bit",
                DbType.DateTimeOffset => "datetimeoffset(7)",
                DbType.Guid => "uniqueidentifier",
                DbType.Int32 => "int",
                DbType.Int64 => "bigint",
                DbType.Binary => "varbinary(max)",
                DbType.String => parameter.Size is >= 0 and <= 4000 ? "nvarchar(4000)" : "nvarchar(max)",
                _ => throw new NotSupportedException($"Unsupported persistence parameter type {parameter.DbType}."),
            };
            if (declarations.Length > 0)
            {
                declarations.Append(',');
            }

            declarations.Append(name).Append(' ').Append(type);
            arguments.Append(',').Append(name);
        }

        var body = command.CreateParameter();
        body.ParameterName = "@WorkableBatch";
        body.DbType = DbType.String;
        body.Size = -1;
        body.Value = command.CommandText;
        command.Parameters.Add(body);
        command.CommandText = RequiredDmlSetOptions +
            $"EXEC sys.sp_executesql @WorkableBatch, N'{declarations}'{arguments};";
        return command;
    }
}
