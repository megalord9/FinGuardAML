using System.Globalization;
using System.Text;
using System.Text.Json;
using FinGuardAML.Models;
using Microsoft.Data.Sqlite;

namespace FinGuardAML.Services;

// Постоянное хранилище SQLite. Для каждой операции открывается своё соединение.
public sealed class TransactionStore
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private readonly string _connectionString;

    public TransactionStore(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var path = configuration["Database:Path"];
        if (string.IsNullOrWhiteSpace(path))
            path = "Data/finguardaml.db";

        var fullPath = Path.GetFullPath(path, environment.ContentRootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();
    }

    // Вызывается до запуска HTTP-сервера. Повторный запуск данные не удаляет.
    public void Initialize()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS transactions (
                transaction_id TEXT PRIMARY KEY NOT NULL,
                client_id TEXT NOT NULL,
                amount TEXT NOT NULL,
                currency TEXT NOT NULL,
                transaction_type TEXT NOT NULL,
                sender_country TEXT NOT NULL,
                receiver_country TEXT NOT NULL,
                counterparty_type TEXT NOT NULL,
                operations_last_30_days INTEGER NOT NULL,
                total_amount_last_30_days TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS risk_assessments (
                transaction_id TEXT PRIMARY KEY NOT NULL
                    REFERENCES transactions(transaction_id) ON DELETE CASCADE,
                amount_rub TEXT NOT NULL,
                rub_per_unit TEXT NOT NULL,
                rate_date TEXT NOT NULL,
                rate_is_stale INTEGER NOT NULL CHECK (rate_is_stale IN (0, 1)),
                risk_score INTEGER NOT NULL CHECK (risk_score BETWEEN 0 AND 100),
                risk_level TEXT NOT NULL CHECK (risk_level IN ('LOW', 'MEDIUM', 'HIGH')),
                triggered_flags_json TEXT NOT NULL,
                screening_status TEXT NOT NULL,
                screening_match_score TEXT,
                screening_matched_name TEXT,
                recommendation TEXT NOT NULL,
                calculated_at_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_risk_assessments_calculated
                ON risk_assessments(calculated_at_utc DESC, transaction_id);
            """;
        command.ExecuteNonQuery();
        EnsureUniqueClientIds(connection, transaction);
        transaction.Commit();
    }

    // Ключ сравнения: без крайних пробелов, с нормализацией Unicode и регистра.
    private static string ClientIdKey(string clientId) =>
        clientId.Trim().Normalize(NormalizationForm.FormC).ToUpperInvariant();

    // Миграция существующей БД выполняется один раз внутри той же транзакции.
    // Сохраняет все GUID, суммы, оценки и связанные записи.
    private static void EnsureUniqueClientIds(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(transactions);";
        bool hasKey = false;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                if (reader.GetString(1) == "client_id_key")
                    hasKey = true;
        }

        if (!hasKey)
        {
            command.CommandText = "ALTER TABLE transactions ADD COLUMN client_id_key TEXT NOT NULL DEFAULT '';";
            command.ExecuteNonQuery();

            // Старейшая запись сохраняет имя; остальные получают свободный суффикс.
            command.CommandText = """
                SELECT t.transaction_id, t.client_id
                FROM transactions AS t
                LEFT JOIN risk_assessments AS r ON r.transaction_id = t.transaction_id
                ORDER BY r.calculated_at_utc, t.transaction_id;
                """;
            var rows = new List<(string Id, string Name)>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    rows.Add((reader.GetString(0), reader.GetString(1)));
            }

            // Не занимаем имена, уже принадлежавшие другим операциям.
            var occupied = new HashSet<string>(rows.Select(row => ClientIdKey(row.Name)), StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            command.CommandText = """
                UPDATE transactions SET client_id = $name, client_id_key = $key
                WHERE transaction_id = $id;
                """;
            var nameParameter = command.Parameters.Add("$name", SqliteType.Text);
            var keyParameter = command.Parameters.Add("$key", SqliteType.Text);
            var idParameter = command.Parameters.Add("$id", SqliteType.Text);

            foreach (var row in rows)
            {
                var name = row.Name.Trim();
                if (name.Length == 0)
                    name = "TRANSACTION-" + row.Id;
                var key = ClientIdKey(name);
                if (!seen.Add(key))
                {
                    var prefix = name;
                    int suffix = 2;
                    do
                    {
                        name = prefix + "-" + suffix.ToString(Culture);
                        key = ClientIdKey(name);
                        suffix++;
                    } while (!occupied.Add(key));
                    seen.Add(key);
                }
                else
                {
                    occupied.Add(key);
                }

                nameParameter.Value = name;
                keyParameter.Value = key;
                idParameter.Value = row.Id;
                command.ExecuteNonQuery();
            }
            command.Parameters.Clear();
        }

        command.CommandText = """
            CREATE UNIQUE INDEX IF NOT EXISTS ux_transactions_client_id_key
                ON transactions(client_id_key);

            CREATE TRIGGER IF NOT EXISTS validate_client_id_key_insert
            BEFORE INSERT ON transactions
            WHEN NEW.client_id_key = ''
            BEGIN
                SELECT RAISE(ABORT, 'client_id_key is required');
            END;
            """;
        command.ExecuteNonQuery();
    }

    public bool ClientIdExists(string clientId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM transactions WHERE client_id_key = $key LIMIT 1;
            """;
        command.Parameters.AddWithValue("$key", ClientIdKey(clientId));
        return command.ExecuteScalar() is not null;
    }

    public void Add(RiskAssessment entry, TransactionRequest request)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO transactions (
                    transaction_id, client_id, client_id_key, amount, currency, transaction_type,
                    sender_country, receiver_country, counterparty_type,
                    operations_last_30_days, total_amount_last_30_days
                ) VALUES (
                    $id, $client, $clientKey, $amount, $currency, $type,
                    $sender, $receiver, $counterpartyType, $operations, $total
                ) ON CONFLICT(client_id_key) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$id", entry.TransactionId.ToString("D"));
            command.Parameters.AddWithValue("$client", entry.ClientId.Trim());
            command.Parameters.AddWithValue("$clientKey", ClientIdKey(entry.ClientId));
            command.Parameters.AddWithValue("$amount", DecimalText(entry.Amount));
            command.Parameters.AddWithValue("$currency", entry.Currency);
            command.Parameters.AddWithValue("$type", request.TransactionType.ToUpperInvariant());
            command.Parameters.AddWithValue("$sender", request.SenderCountry);
            command.Parameters.AddWithValue("$receiver", request.ReceiverCountry);
            command.Parameters.AddWithValue("$counterpartyType", request.CounterpartyType.ToUpperInvariant());
            command.Parameters.AddWithValue("$operations", request.OperationsLast30Days);
            command.Parameters.AddWithValue("$total", DecimalText(request.TotalAmountLast30Days));
            if (command.ExecuteNonQuery() == 0)
                throw new DuplicateClientIdException();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO risk_assessments (
                    transaction_id, amount_rub, rub_per_unit, rate_date, rate_is_stale,
                    risk_score, risk_level, triggered_flags_json, screening_status,
                    screening_match_score, screening_matched_name, recommendation, calculated_at_utc
                ) VALUES (
                    $id, $amountRub, $rubPerUnit, $rateDate, $rateIsStale,
                    $riskScore, $riskLevel, $flags, $screeningStatus,
                    $matchScore, $matchedName, $recommendation, $calculatedAt
                );
                """;
            command.Parameters.AddWithValue("$id", entry.TransactionId.ToString("D"));
            command.Parameters.AddWithValue("$amountRub", DecimalText(entry.AmountRub));
            command.Parameters.AddWithValue("$rubPerUnit", DecimalText(entry.RubPerUnit));
            command.Parameters.AddWithValue("$rateDate", entry.RateDate.ToString("yyyy-MM-dd", Culture));
            command.Parameters.AddWithValue("$rateIsStale", entry.RateIsStale ? 1 : 0);
            command.Parameters.AddWithValue("$riskScore", entry.RiskScore);
            command.Parameters.AddWithValue("$riskLevel", entry.RiskLevel);
            command.Parameters.AddWithValue("$flags", JsonSerializer.Serialize(entry.TriggeredFlags));
            command.Parameters.AddWithValue("$screeningStatus", entry.ScreeningStatus);
            command.Parameters.AddWithValue("$matchScore",
                entry.ScreeningMatchScore.HasValue
                    ? (object)DecimalText(entry.ScreeningMatchScore.Value)
                    : DBNull.Value);
            command.Parameters.AddWithValue("$matchedName", (object?)entry.ScreeningMatchedName ?? DBNull.Value);
            command.Parameters.AddWithValue("$recommendation", entry.Recommendation);
            command.Parameters.AddWithValue("$calculatedAt",
                entry.CalculatedAtUtc.ToUniversalTime().ToString("O", Culture));
            command.ExecuteNonQuery();
        }

        // Либо обе строки сохранены, либо при ошибке обе откатываются.
        transaction.Commit();
    }

    private const string SelectAssessment = """
        SELECT t.transaction_id, t.client_id, t.amount, t.currency,
               r.amount_rub, r.rub_per_unit, r.rate_date, r.rate_is_stale,
               r.risk_score, r.risk_level, r.triggered_flags_json, r.screening_status,
               r.screening_match_score, r.screening_matched_name, r.recommendation, r.calculated_at_utc
        FROM transactions AS t
        INNER JOIN risk_assessments AS r ON r.transaction_id = t.transaction_id
        """;

    public RiskAssessment? Find(Guid id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectAssessment + "\nWHERE t.transaction_id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public IReadOnlyList<RiskAssessment> GetAll()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectAssessment + "\nORDER BY r.calculated_at_utc DESC, t.transaction_id;";
        using var reader = command.ExecuteReader();
        var results = new List<RiskAssessment>();
        while (reader.Read())
            results.Add(Read(reader));
        return results;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // SQLite не имеет типа DECIMAL: TEXT сохраняет точность денежных сумм.
    private static string DecimalText(decimal value) => value.ToString(Culture);
    private static decimal ReadDecimal(SqliteDataReader reader, int index) =>
        decimal.Parse(reader.GetString(index), Culture);

    private static RiskAssessment Read(SqliteDataReader reader) => new()
    {
        TransactionId = Guid.Parse(reader.GetString(0)),
        ClientId = reader.GetString(1),
        Amount = ReadDecimal(reader, 2),
        Currency = reader.GetString(3),
        AmountRub = ReadDecimal(reader, 4),
        RubPerUnit = ReadDecimal(reader, 5),
        RateDate = DateOnly.ParseExact(reader.GetString(6), "yyyy-MM-dd", Culture),
        RateIsStale = reader.GetInt64(7) != 0,
        RiskScore = reader.GetInt32(8),
        RiskLevel = reader.GetString(9),
        TriggeredFlags = JsonSerializer.Deserialize<List<string>>(reader.GetString(10)) ?? new(),
        ScreeningStatus = reader.GetString(11),
        ScreeningMatchScore = reader.IsDBNull(12) ? null : ReadDecimal(reader, 12),
        ScreeningMatchedName = reader.IsDBNull(13) ? null : reader.GetString(13),
        Recommendation = reader.GetString(14),
        CalculatedAtUtc = DateTimeOffset.ParseExact(reader.GetString(15), "O", Culture)
    };
}

// Конфликт имени операции, а не сбой доступа к SQLite.
public sealed class DuplicateClientIdException : Exception
{
    public const string ErrorMessage = "Такой идентификатор клиента уже существует. Введите другой.";

    public DuplicateClientIdException() : base(ErrorMessage) { }
}
