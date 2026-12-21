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

    RiskAssessment Result(int score, int minute) => new()
    {
        TransactionId = Guid.NewGuid(),
        ClientId = input.ClientId,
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

    var created = Result(70, 0);
    var newer = Result(75, 1);
    var rejected = Result(101, 2);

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

    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, ForeignKeys = true }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM transactions WHERE transaction_id = $id;";
        command.Parameters.AddWithValue("$id", rejected.TransactionId.ToString("D"));
        Assert(Convert.ToInt64(command.ExecuteScalar()) == 0L, "Incomplete transaction was not rolled back.");
    }

    Console.WriteLine("OK: SQLite persistence, ordering, exact values, lookup, rollback.");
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
