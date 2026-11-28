using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using MySql.Data.MySqlClient;

namespace OpenNet.Server.Infrastructure;

internal static class DirectoryDatabaseSchema
{
    public static async Task EnsureCreatedAsync(DbContext context)
    {
        if (context.Database.GetDbConnection() is not MySqlConnection connection)
        {
            await context.Database.EnsureCreatedAsync();
            return;
        }

        try
        {
            await context.Database.OpenConnectionAsync();
        }
        catch (MySqlException error) when (error.Number == 1049) // ER_BAD_DB_ERROR
        {
            try
            {
                await context.GetService<IRelationalDatabaseCreator>().CreateAsync();
            }
            catch (MySqlException createError) when (createError.Number == 1007) // ER_DB_CREATE_EXISTS
            {
                // Another instance created the database before we could.
            }
            await context.Database.OpenConnectionAsync();
        }

        try
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = "SELECT GET_LOCK(SHA2(CONCAT('opennet-schema:', DATABASE()), 256), 20)";
            object? result = await command.ExecuteScalarAsync();
            if (result is null or DBNull || Convert.ToInt32(result) != 1)
            {
                throw new InvalidOperationException("Could not acquire the OpenNet MySQL schema lock.");
            }

            try
            {
                await CreateMissingObjectsAsync(context, command);
            }
            finally
            {
                command.CommandText = "SELECT RELEASE_LOCK(SHA2(CONCAT('opennet-schema:', DATABASE()), 256))";
                await command.ExecuteScalarAsync();
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task CreateMissingObjectsAsync(DbContext context, DbCommand command)
    {
        // EnsureCreated skips a model as soon as it sees any table. Read the
        // actual objects so both contexts can bootstrap and resume partial DDL.
        command.CommandText = """
            SELECT TABLE_NAME, NULL AS INDEX_NAME
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE'
            UNION ALL
            SELECT DISTINCT TABLE_NAME, INDEX_NAME
            FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
            """;
        var existing = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        await using (DbDataReader reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                string table = reader.GetString(0);
                if (!existing.TryGetValue(table, out HashSet<string>? indexes))
                {
                    existing[table] = indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                if (!reader.IsDBNull(1))
                {
                    indexes.Add(reader.GetString(1));
                }
            }
        }

        IModel model = context.GetService<IDesignTimeModel>().Model;
        IReadOnlyList<MigrationOperation> missing = context.GetService<IMigrationsModelDiffer>()
            .GetDifferences(null, model.GetRelationalModel())
            .Where(operation => operation switch
            {
                CreateTableOperation table => !existing.ContainsKey(table.Name),
                CreateIndexOperation index => !existing.TryGetValue(index.Table, out var names)
                    || !names.Contains(index.Name),
                _ => false
            }).ToArray();

        foreach (MigrationCommand migrationCommand in context.GetService<IMigrationsSqlGenerator>()
            .Generate(missing, model))
        {
            await context.Database.ExecuteSqlRawAsync(migrationCommand.CommandText);
        }
    }
}
