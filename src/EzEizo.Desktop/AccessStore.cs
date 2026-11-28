using System.Data;
using System.Data.OleDb;
using System.Security.Cryptography;
using System.Text.Json;

namespace EzEizo.Desktop;

internal sealed partial class AccessStore : IDisposable
{
    private static readonly string[] Tables =
    [
        "Users", "Squadrons", "Aircraft", "Locations", "Systems", "Components", "Forms",
        "FaultDetails", "KeyLoadDetails", "FormParticipants", "KeyLoadAircraft", "FormActions",
        "FormUnits", "FormTools", "FormMaterials", "FormInspections", "FormSignatures",
        "FormNotes", "AircraftConstants", "FormEvents", "ToolCatalog", "Attendance",
        "DutyAssignments", "EditLocks", "Metadata", "Issues", "KeyLoads", "Roles",
        "KeyHistory", "PersonalNumbers", "SystemCatalog", "ComponentCatalog", "Credentials"
    ];

    private readonly string databasePath;
    private string? currentUid;
    public bool IsAuthenticated => currentUid is not null;

    public AccessStore(string databasePath) => this.databasePath = databasePath;

    private OleDbConnection Connect()
    {
        var connection = new OleDbConnection($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={databasePath};Persist Security Info=False;");
        connection.Open();
        return connection;
    }

    public void VerifyAndInitialize()
    {
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("קובץ הנתונים data/EzEizo.accdb חסר ליד שני קובצי ה־EXE.");
        try
        {
            using var connection = Connect();
            var existing = connection.GetSchema("Tables").Rows.Cast<DataRow>()
                .Select(row => Convert.ToString(row["TABLE_NAME"]) ?? "")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var table in Tables.Where(t => !existing.Contains(t)))
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"CREATE TABLE [{table}] ([ID] TEXT(100) NOT NULL, [Payload] MEMO, [UpdatedAt] DATETIME, [Version] TEXT(36), CONSTRAINT [PK_{table}] PRIMARY KEY ([ID]))";
                command.ExecuteNonQuery();
            }
        }
        catch (OleDbException error)
        {
            throw new InvalidOperationException("לא ניתן לפתוח את מסד הנתונים. ודא שקובץ Access אינו נעול וש־Microsoft 365 Access Runtime בגירסת 64 סיביות מותקן. " + error.Message, error);
        }
    }

    private static string CheckTable(string? table)
    {
        if (table == null || !Tables.Contains(table, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("טבלה לא מוכרת");
        return Tables.First(t => t.Equals(table, StringComparison.OrdinalIgnoreCase));
    }

    public object[] List(string table)
    {
        table = CheckTable(table);
        using var connection = Connect();
        using var command = new OleDbCommand($"SELECT [ID], [Payload], [Version] FROM [{table}]", connection);
        using var reader = command.ExecuteReader();
        var result = new List<object>();
        while (reader.Read())
            result.Add(new { id = reader.GetString(0), payload = JsonDocument.Parse(reader.GetString(1)).RootElement.Clone(),
                updatedAt = reader.GetString(2) });
        return result.ToArray();
    }

    public object? Get(string table, string id)
    {
        table = CheckTable(table);
        using var connection = Connect();
        using var command = new OleDbCommand($"SELECT [Payload], [Version] FROM [{table}] WHERE [ID] = ?", connection);
        command.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new { id, payload = JsonDocument.Parse(reader.GetString(0)).RootElement.Clone(),
            updatedAt = reader.GetString(1) };
    }

    public object Save(string table, string id, JsonElement payload)
    {
        table = CheckTable(table);
        if (id.Length is < 1 or > 100 || payload.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("נתונים לא תקינים");
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        try
        {
            if (Program.Role == "technician" && table is not ("FormNotes" or "Forms" or "FormEvents" or "Issues" or "KeyLoads" or "EditLocks"))
                throw new UnauthorizedAccessException("הטכנאי אינו מורשה לעדכן טבלה זו");
            if (table is "Forms" or "Issues" or "KeyLoads") ValidateFormChange(connection, transaction, table, id, payload);
            using var update = new OleDbCommand($"UPDATE [{table}] SET [Payload] = ?, [UpdatedAt] = ?, [Version] = ? WHERE [ID] = ?", connection, transaction);
            update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
            update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
            update.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
            update.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
            if (update.ExecuteNonQuery() == 0)
            {
                if (Program.Role == "technician" && table is "Forms" or "Issues" or "KeyLoads")
                    throw new UnauthorizedAccessException("רק המטיס יכול לפתוח טופס חדש");
                using var insert = new OleDbCommand($"INSERT INTO [{table}] ([ID], [Payload], [UpdatedAt], [Version]) VALUES (?, ?, ?, ?)", connection, transaction);
                insert.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                insert.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
                insert.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
                insert.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
            return new { id, savedAt = DateTime.UtcNow.ToString("O") };
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private static void ValidateFormChange(OleDbConnection connection, OleDbTransaction transaction, string table, string id, JsonElement next)
    {
        using var command = new OleDbCommand($"SELECT [Payload] FROM [{table}] WHERE [ID] = ?", connection, transaction);
        command.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
        var oldJson = command.ExecuteScalar() as string;
        if (oldJson == null) return;
        using var old = JsonDocument.Parse(oldJson);
        var previousStatus = old.RootElement.GetProperty("status").GetString();
        var nextStatus = next.GetProperty("status").GetString();
        if (previousStatus == "closed") throw new InvalidOperationException("טופס סגור אינו ניתן לעריכה");
        if (Program.Role == "technician" && previousStatus != nextStatus && !(previousStatus == "open" && nextStatus == "pendingReview"))
            throw new UnauthorizedAccessException("מעבר מצב אינו מורשה לטכנאי");
        if (Program.Role == "technician" && previousStatus != "open")
            throw new InvalidOperationException("טופס שהוגש אינו ניתן לעריכה");
    }

    public object Batch(JsonElement args)
    {
        var writes = args.GetProperty("writes").EnumerateArray().ToArray();
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        try
        {
            foreach (var read in args.GetProperty("reads").EnumerateArray())
            {
                var table = CheckTable(read.GetProperty("table").GetString());
                var id = read.GetProperty("id").GetString();
                using var command = new OleDbCommand($"SELECT [Version] FROM [{table}] WHERE [ID] = ?", connection, transaction);
                command.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                var found = command.ExecuteScalar();
                var expected = read.TryGetProperty("updatedAt", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString() : null;
                if (found == null && expected != null || found != null && expected == null ||
                    found != null && expected != null && (string)found != expected)
                    throw new InvalidOperationException("הנתונים השתנו במחשב אחר. רענן ונסה שוב.");
            }
            foreach (var write in writes)
            {
                var table = CheckTable(write.GetProperty("table").GetString());
                var id = write.GetProperty("id").GetString()!;
                var operation = write.GetProperty("operation").GetString();
                if (Program.Role == "technician" && table is not ("Issues" or "KeyLoads" or "EditLocks" or "FormNotes" or "FormEvents"))
                    throw new UnauthorizedAccessException("הטכנאי אינו מורשה לעדכן טבלה זו");
                if (operation == "delete")
                {
                    using var remove = new OleDbCommand($"DELETE FROM [{table}] WHERE [ID] = ?", connection, transaction);
                    remove.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                    remove.ExecuteNonQuery();
                    continue;
                }
                var payload = write.GetProperty("payload");
                if (table is "Issues" or "KeyLoads") ValidateFormChange(connection, transaction, table, id, payload);
                using var update = new OleDbCommand($"UPDATE [{table}] SET [Payload] = ?, [UpdatedAt] = ?, [Version] = ? WHERE [ID] = ?", connection, transaction);
                update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
                update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
                update.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
                update.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                if (update.ExecuteNonQuery() == 0)
                {
                    if (Program.Role == "technician" && table is "Issues" or "KeyLoads")
                        throw new UnauthorizedAccessException("רק המטיס יכול לפתוח טופס חדש");
                    using var insert = new OleDbCommand($"INSERT INTO [{table}] ([ID], [Payload], [UpdatedAt], [Version]) VALUES (?, ?, ?, ?)", connection, transaction);
                    insert.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                    insert.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
                    insert.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
                    insert.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
                    insert.ExecuteNonQuery();
                }
            }
            transaction.Commit();
            return new { saved = writes.Length };
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public object Login(string personalNumber, string password)
    {
        // Imported users receive a new temporary password; Firebase never exposes their existing passwords.
        using var connection = Connect();
        if (!System.Text.RegularExpressions.Regex.IsMatch(personalNumber, "^[1-9][0-9]{6}$") || password.Length != 7)
            throw new ArgumentException("יש להזין מספר אישי בן 7 ספרות וסיסמה בת 7 תווים.");
        using (var count = new OleDbCommand("SELECT COUNT(*) FROM [Credentials]", connection))
        {
            if (Convert.ToInt32(count.ExecuteScalar()) == 0 && Program.Role == "metis")
            {
                var created = CreateCredential(personalNumber, password);
                using var firstRole = JsonDocument.Parse(JsonSerializer.Serialize(new { role = "manager", active = true, personalNumber, name = "מטיס" }));
                Save("Roles", created, firstRole.RootElement);
                using var numberMapping = JsonDocument.Parse(JsonSerializer.Serialize(new { uid = created }));
                Save("PersonalNumbers", personalNumber, numberMapping.RootElement);
                currentUid = created;
                return new { uid = created, personalNumber, email = "", name = "מטיס", role = "manager" };
            }
        }
        string? userId;
        using (var numberLookup = new OleDbCommand("SELECT [Payload] FROM [PersonalNumbers] WHERE [ID] = ?", connection))
        {
            numberLookup.Parameters.Add("@number", OleDbType.VarWChar).Value = personalNumber;
            var raw = numberLookup.ExecuteScalar() as string;
            if (raw == null) throw new UnauthorizedAccessException("המספר האישי או הסיסמה אינם נכונים, או שהחשבון אינו מורשה ליישום זה.");
            using var mapping = JsonDocument.Parse(raw);
            userId = mapping.RootElement.GetProperty("uid").GetString();
        }
        if (string.IsNullOrWhiteSpace(userId)) throw new UnauthorizedAccessException("המספר האישי או הסיסמה אינם נכונים.");
        using var credentialCommand = new OleDbCommand("SELECT [Payload] FROM [Credentials] WHERE [ID] = ?", connection);
        credentialCommand.Parameters.Add("@id", OleDbType.VarWChar).Value = userId;
        var credentialJson = credentialCommand.ExecuteScalar() as string;
        if (credentialJson == null) throw new UnauthorizedAccessException("המספר האישי או הסיסמה אינם נכונים.");
        using var account = JsonDocument.Parse(credentialJson);
        var data = account.RootElement;
        if (!data.TryGetProperty("passwordSalt", out var salt) || !data.TryGetProperty("passwordHash", out var hash))
            throw new UnauthorizedAccessException("המספר האישי או הסיסמה אינם נכונים.");
        var derived = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(salt.GetString()!), 210_000, HashAlgorithmName.SHA256, 32);
        if (!CryptographicOperations.FixedTimeEquals(derived, Convert.FromBase64String(hash.GetString()!)))
            throw new UnauthorizedAccessException("המספר האישי או הסיסמה אינם נכונים.");
        using var roleCommand = new OleDbCommand("SELECT [Payload] FROM [Roles] WHERE [ID] = ?", connection);
        roleCommand.Parameters.Add("@id", OleDbType.VarWChar).Value = userId;
        var roleJson = roleCommand.ExecuteScalar() as string;
        if (roleJson == null) throw new UnauthorizedAccessException("המספר האישי או הסיסמה אינם נכונים.");
        using var roleRecord = JsonDocument.Parse(roleJson);
        var profile = roleRecord.RootElement;
        if (profile.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.False)
            throw new UnauthorizedAccessException("החשבון הושבת.");
        var role = profile.GetProperty("role").GetString();
        if (role != (Program.Role == "metis" ? "manager" : "technician"))
            throw new UnauthorizedAccessException("החשבון אינו מורשה ליישום זה.");
        currentUid = userId;
        return new { uid = userId, personalNumber, email = profile.TryGetProperty("email", out var email) ? email.GetString() ?? "" : "", name = profile.TryGetProperty("name", out var name) ? name.GetString() : "", role };
    }

    public object RegisterUser(string personalNumber, string password, string email)
    {
        RequireManager();
        if (!System.Text.RegularExpressions.Regex.IsMatch(personalNumber, "^[1-9][0-9]{6}$") || password.Length != 7)
            throw new ArgumentException("נדרש מספר אישי תקין בן 7 ספרות וסיסמה בת 7 תווים.");
        using var connection = Connect();
        using var exists = new OleDbCommand("SELECT COUNT(*) FROM [PersonalNumbers] WHERE [ID] = ?", connection);
        exists.Parameters.Add("@number", OleDbType.VarWChar).Value = personalNumber;
        if (Convert.ToInt32(exists.ExecuteScalar()) != 0) throw new ArgumentException("המספר האישי כבר משויך למשתמש אחר.");
        return new { uid = CreateCredential(personalNumber, password, email: email.Trim()) };
    }

    private string CreateCredential(string personalNumber, string password, string? uid = null, string email = "")
    {
        uid ??= Guid.NewGuid().ToString("N");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 210_000, HashAlgorithmName.SHA256, 32);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { email, personalNumber, passwordSalt = Convert.ToBase64String(salt), passwordHash = Convert.ToBase64String(hash) }));
        Save("Credentials", uid, payload.RootElement);
        return uid;
    }

    private string GetPersonalNumber(string uid)
    {
        var role = Get("Roles", uid) ?? throw new ArgumentException("פרטי המשתמש לא נמצאו");
        using var source = JsonDocument.Parse(JsonSerializer.Serialize(role));
        return source.RootElement.GetProperty("payload").GetProperty("personalNumber").GetString()
            ?? throw new ArgumentException("למשתמש לא הוגדר מספר אישי");
    }

    private string GetEmail(string uid)
    {
        var role = Get("Roles", uid) ?? throw new ArgumentException("פרטי המשתמש לא נמצאו");
        using var source = JsonDocument.Parse(JsonSerializer.Serialize(role));
        var payload = source.RootElement.GetProperty("payload");
        return payload.TryGetProperty("email", out var email) ? email.GetString() ?? "" : "";
    }

    private void RequireManager()
    {
        if (Program.Role != "metis" || currentUid == null) throw new UnauthorizedAccessException("נדרשת כניסת מטיס");
    }

    public object Logout()
    {
        currentUid = null;
        return new { success = true };
    }

    public object ResetPassword(string uid)
    {
        RequireManager();
        if (Get("Credentials", uid) == null) throw new ArgumentException("משתמש לא נמצא");
        var personalNumber = GetPersonalNumber(uid);
        var temporary = RandomNumberGenerator.GetInt32(1_000_000, 10_000_000).ToString();
        CreateCredential(personalNumber, temporary, uid, GetEmail(uid));
        var role = Get("Roles", uid);
        if (role != null)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(role));
            var fields = document.RootElement.GetProperty("payload").Deserialize<Dictionary<string, JsonElement>>()!;
            fields["passwordResetRequired"] = JsonSerializer.SerializeToElement(true);
            fields["passwordResetAt"] = JsonSerializer.SerializeToElement(DateTime.UtcNow.ToString("O"));
            using var updated = JsonDocument.Parse(JsonSerializer.Serialize(fields));
            Save("Roles", uid, updated.RootElement);
        }
        return new { temporaryPassword = temporary };
    }

    public object ChangePassword(string password)
    {
        if (currentUid == null || password.Length != 7) throw new UnauthorizedAccessException("יש להתחבר ולבחור סיסמה בת 7 תווים בדיוק.");
        var personalNumber = GetPersonalNumber(currentUid);
        CreateCredential(personalNumber, password, currentUid, GetEmail(currentUid));
        var role = Get("Roles", currentUid)!;
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(role));
        var fields = document.RootElement.GetProperty("payload").Deserialize<Dictionary<string, JsonElement>>()!;
        fields["passwordResetRequired"] = JsonSerializer.SerializeToElement(false);
        using var updated = JsonDocument.Parse(JsonSerializer.Serialize(fields));
        Save("Roles", currentUid, updated.RootElement);
        return new { success = true };
    }

    public object DeleteUser(string uid)
    {
        RequireManager();
        var role = Get("Roles", uid);
        string? personalNumber = null;
        if (role != null)
        {
            using var profile = JsonDocument.Parse(JsonSerializer.Serialize(role));
            if (profile.RootElement.GetProperty("payload").TryGetProperty("personalNumber", out var number))
                personalNumber = number.GetString();
        }
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        foreach (var table in new[] { "Credentials", "Roles" })
        {
            using var command = new OleDbCommand($"DELETE FROM [{table}] WHERE [ID] = ?", connection, transaction);
            command.Parameters.Add("@id", OleDbType.VarWChar).Value = uid;
            command.ExecuteNonQuery();
        }
        if (!string.IsNullOrWhiteSpace(personalNumber))
        {
            using var numberCommand = new OleDbCommand("DELETE FROM [PersonalNumbers] WHERE [ID] = ?", connection, transaction);
            numberCommand.Parameters.Add("@number", OleDbType.VarWChar).Value = personalNumber;
            numberCommand.ExecuteNonQuery();
        }
        transaction.Commit();
        return new { success = true };
    }

    public object Transition(JsonElement args)
    {
        var id = args.GetProperty("id").GetString()!;
        var action = args.GetProperty("action").GetString();
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var read = new OleDbCommand("SELECT [Payload] FROM [Forms] WHERE [ID] = ?", connection, transaction);
            read.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
            var raw = read.ExecuteScalar() as string ?? throw new InvalidOperationException("הטופס לא נמצא");
            using var current = JsonDocument.Parse(raw);
            var data = current.RootElement.Deserialize<Dictionary<string, JsonElement>>()!;
            var status = data["status"].GetString();
            var target = action switch
            {
                "submit" when Program.Role == "technician" && status == "open" => "pendingReview",
                "reopen" when Program.Role == "metis" && status == "pendingReview" => "open",
                "close" when Program.Role == "metis" && status == "pendingReview" => "closed",
                _ => throw new InvalidOperationException("מעבר מצב אינו מורשה")
            };
            if (action == "submit" && (!data.TryGetValue("safetySignature", out var signed) || signed.GetString()?.Length < 100))
                throw new InvalidOperationException("חסרה חתימת בטיחות מטוס");
            data["status"] = JsonSerializer.SerializeToElement(target);
            data["updatedAt"] = JsonSerializer.SerializeToElement(DateTime.UtcNow.ToString("O"));
            using var update = new OleDbCommand("UPDATE [Forms] SET [Payload] = ?, [UpdatedAt] = ?, [Version] = ? WHERE [ID] = ?", connection, transaction);
            update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = JsonSerializer.Serialize(data);
            update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
            update.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
            update.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
            update.ExecuteNonQuery();
            transaction.Commit();
            return new { id, status = target };
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public void Dispose() { }
}
