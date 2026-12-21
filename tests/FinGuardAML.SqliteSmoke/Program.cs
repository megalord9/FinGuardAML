using System.Text.Json;
using FinGuardAML.Models;
using FinGuardAML.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;

var directory = Path.Combine(Path.GetTempPath(), "finguard-sqlite-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = Array.Empty<string>(),
        ContentRootPath = directory,
        EnvironmentName = "Production"
    });
    var path = Path.Combine(directory, "test.db");
    builder.Configuration["Database:Path"] = path;
    TransactionStore CreateStore() => new(builder.Configuration, builder.Environment);

    var input = new TransactionRequest
    {
        ClientId = "TEST-'001",
        Amount = 123456789012.34m,
        Currency = "RUB",
        CounterpartyName = "Fictitious Company",
        CounterpartyType = "COMPANY",
        OperationsLast30Days = 1,
        TotalAmountLast30Days = 123456789012.34m
    };

    RiskAssessment Result(int score, int minute, string clientId) => new()
    {
        TransactionId = Guid.NewGuid(),
        ClientId = clientId,
        Amount = input.Amount,
        Currency = input.Currency,
        AmountRub = input.Amount,
        RubPerUnit = 1.00001m,
        RateDate = new DateOnly(2026, 12, 21),
        RiskScore = score,
        RiskLevel = "HIGH",
        TriggeredFlags = new() { "Проверка суммы", "Тест JSON: \"строка\"" },
        ScreeningStatus = "POSSIBLE_MATCH",
        ScreeningMatchScore = 0.912345m,
        ScreeningMatchedName = "Fictitious match",
        Recommendation = "MANUAL_REVIEW",
        CalculatedAtUtc = new DateTimeOffset(2026, 12, 21, 12, minute, 0, TimeSpan.Zero)
    };

    var created = Result(70, 0, input.ClientId);
    var newer = Result(75, 1, "TEST-002");
    var rejected = Result(101, 2, "TEST-INVALID");

    var store = CreateStore();
    store.Initialize();
    Assert(store.GetAll().Count == 0, "New database must be empty.");
    store.Add(created, input);
    store.Add(newer, input);

    // Создаём новый экземпляр хранилища, читающий тот же файл.
    var reopened = CreateStore();
    reopened.Initialize();
    Assert(File.Exists(path), "Database file was not created.");
    Assert(reopened.GetAll().Select(x => x.TransactionId)
        .SequenceEqual(new[] { newer.TransactionId, created.TransactionId }), "Unexpected ordering.");
    Assert(JsonSerializer.Serialize(reopened.Find(created.TransactionId)) ==
        JsonSerializer.Serialize(created), "Assessment was not restored exactly.");
    Assert(reopened.Find(Guid.NewGuid()) is null, "Unknown transaction must return null.");
    Assert(reopened.ClientIdExists("  test-'001  "), "Case and whitespace must not bypass uniqueness.");
    try
    {
        reopened.Add(Result(70, 3, "  test-'001  "), input);
        throw new Exception("Duplicate client ID accepted.");
    }
    catch (DuplicateClientIdException)
    {
        Assert(reopened.GetAll().Count == 2, "Duplicate generated an extra row.");
    }

    // Недопустимый балл нарушит CHECK второй таблицы: первая вставка тоже откатывается.
    try
    {
        reopened.Add(rejected, input);
        throw new Exception("Invalid score was accepted.");
    }
    catch (SqliteException)
    {
        // Expected constraint violation.
    }

    Assert(!reopened.ClientIdExists(rejected.ClientId), "Rejected transaction reserved the name.");

    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, ForeignKeys = true }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM transactions WHERE transaction_id = $id;";
        command.Parameters.AddWithValue("$id", rejected.TransactionId.ToString("D"));
        Assert(Convert.ToInt64(command.ExecuteScalar()) == 0L, "Incomplete transaction was not rolled back.");
    }

    // Имитируем базу старой версии с повтором и уже занятым суффиксом -2.
    var reserved = Result(70, 4, input.ClientId + "-2");
    reopened.Add(reserved, input);
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, ForeignKeys = true }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DROP TRIGGER validate_client_id_key_insert;
            DROP INDEX ux_transactions_client_id_key;
            ALTER TABLE transactions DROP COLUMN client_id_key;
            UPDATE transactions SET client_id = $name WHERE transaction_id = $id;
            """;
        command.Parameters.AddWithValue("$name", input.ClientId);
        command.Parameters.AddWithValue("$id", newer.TransactionId.ToString("D"));
        command.ExecuteNonQuery();
    }

    var migrated = CreateStore();
    migrated.Initialize();
    Assert(migrated.GetAll().Count == 3, "Migration lost records.");
    Assert(migrated.Find(created.TransactionId)?.ClientId == created.ClientId, "First name changed.");
    Assert(migrated.Find(newer.TransactionId)?.ClientId == input.ClientId + "-3", "Duplicate not renamed safely.");
    Assert(migrated.Find(reserved.TransactionId)?.ClientId == reserved.ClientId, "Existing suffix lost.");
    Assert(migrated.Find(newer.TransactionId)?.RiskScore == newer.RiskScore, "Risk result was lost.");
    migrated.Initialize();
    Assert(migrated.Find(newer.TransactionId)?.ClientId == input.ClientId + "-3", "Migration is not idempotent.");

    Console.WriteLine("OK: SQLite persistence, ordering, exact values, lookup, rollback, unique client IDs, migration.");
}
finally
{
    SqliteConnection.ClearAllPools();
    Directory.Delete(directory, recursive: true);
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
