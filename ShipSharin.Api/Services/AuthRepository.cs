using Npgsql;

namespace ShipSharin.Api.Services;

public sealed record UserAccountRecord(
    long UserId,
    string Username,
    string PasswordHash,
    string Role,
    bool IsActive
);

public sealed record SessionUserDto(
    long UserId,
    string Username,
    string Role
);

public sealed record UserSummaryDto(
    long UserId,
    string Username,
    string Role,
    bool IsActive
);

public sealed class AuthRepository(string connectionString, PasswordService passwordService)
{
    public async Task<UserAccountRecord?> FindByUsernameAsync(string username, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT user_id, username, password_hash, role, is_active
            FROM users
            WHERE LOWER(username) = LOWER(@username)
            LIMIT 1;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("username", username.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new UserAccountRecord(
            UserId: reader.GetInt64(0),
            Username: reader.GetString(1),
            PasswordHash: reader.GetString(2),
            Role: reader.GetString(3),
            IsActive: reader.GetBoolean(4)
        );
    }

    public async Task EnsureSeedUsersAsync(CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var seeds = new[]
        {
            ("admin", "AdminPassword123!", "Admin"),
            ("standard", "StandardPassword123!", "Standard")
        };

        foreach (var (username, plainPassword, role) in seeds)
        {
            string hash = passwordService.HashPassword(plainPassword);

            const string sql = """
                INSERT INTO users (username, password_hash, role, is_active)
                VALUES (@username, @passwordHash, @role, TRUE)
                ON CONFLICT (username) DO UPDATE
                SET password_hash = EXCLUDED.password_hash,
                    role = EXCLUDED.role,
                    is_active = TRUE;
                """;

            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("username", username);
            cmd.Parameters.AddWithValue("passwordHash", hash);
            cmd.Parameters.AddWithValue("role", role);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
    // /////////////////////////////////////////////////////////////////
    

    public async Task<IReadOnlyList<UserSummaryDto>> GetUsersAsync(CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
        SELECT user_id, username, role, is_active
        FROM users
        ORDER BY user_id ASC;
        """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var users = new List<UserSummaryDto>();
        while (await reader.ReadAsync(ct))
        {
            users.Add(new UserSummaryDto(
                UserId: reader.GetInt64(0),
                Username: reader.GetString(1),
                Role: reader.GetString(2),
                IsActive: reader.GetBoolean(3)
            ));
        }

        return users;
    }

    public async Task<(bool Ok, string? Error, UserSummaryDto? User)> CreateStandardUserAsync(
        string username,
        string plainPassword,
        CancellationToken ct)
    {
        string cleanUsername = username.Trim();
        if (string.IsNullOrWhiteSpace(cleanUsername) || string.IsNullOrEmpty(plainPassword))
        {
            return (false, "Username and password are required.", null);
        }

        var existing = await FindByUsernameAsync(cleanUsername, ct);
        if (existing is not null)
        {
            return (false, "Username already exists.", null);
        }

        string passwordHash = passwordService.HashPassword(plainPassword);

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
        INSERT INTO users (username, password_hash, role, is_active)
        VALUES (@username, @passwordHash, 'Standard', TRUE)
        RETURNING user_id, username, role, is_active;
        """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("username", cleanUsername);
        cmd.Parameters.AddWithValue("passwordHash", passwordHash);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);

        return (
            true,
            null,
            new UserSummaryDto(
                UserId: reader.GetInt64(0),
                Username: reader.GetString(1),
                Role: reader.GetString(2),
                IsActive: reader.GetBoolean(3)
            )
        );
    }

    public async Task<(bool Ok, string? Error)> ChangePasswordAsync(
        long targetUserId,
        string newPassword,
        long actorUserId,
        bool actorIsAdmin,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 4)
        {
            return (false, "New password must be at least 4 characters.");
        }

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string lookupSql = """
        SELECT user_id, role
        FROM users
        WHERE user_id = @userId AND is_active = TRUE;
        """;

        string? targetRole = null;
        await using (var lookupCmd = new NpgsqlCommand(lookupSql, conn))
        {
            lookupCmd.Parameters.AddWithValue("userId", targetUserId);
            await using var reader = await lookupCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return (false, "User not found.");
            }
            targetRole = reader.GetString(1);
        }

        bool isSelf = targetUserId == actorUserId;
        bool isStandardTarget = string.Equals(targetRole, "Standard", StringComparison.OrdinalIgnoreCase);

        if (!actorIsAdmin || (!isSelf && !isStandardTarget))
        {
            return (false, "Admin can only change passwords for themselves or Standard accounts.");
        }

        string newHash = passwordService.HashPassword(newPassword);

        const string updateSql = """
        UPDATE users
        SET password_hash = @passwordHash
        WHERE user_id = @userId;
        """;

        await using var updateCmd = new NpgsqlCommand(updateSql, conn);
        updateCmd.Parameters.AddWithValue("passwordHash", newHash);
        updateCmd.Parameters.AddWithValue("userId", targetUserId);
        await updateCmd.ExecuteNonQueryAsync(ct);

        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> DeleteStandardUserAsync(
        long targetUserId,
        long actorUserId,
        CancellationToken ct)
    {
        if (targetUserId == actorUserId)
        {
            return (false, "You cannot delete your own active account.");
        }

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string lookupSql = """
        SELECT role
        FROM users
        WHERE user_id = @userId;
        """;

        string? targetRole = null;
        await using (var lookupCmd = new NpgsqlCommand(lookupSql, conn))
        {
            lookupCmd.Parameters.AddWithValue("userId", targetUserId);
            await using var reader = await lookupCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return (false, "User not found.");
            }
            targetRole = reader.GetString(0);
        }

        if (!string.Equals(targetRole, "Standard", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Only Standard accounts can be deleted.");
        }

        const string deleteSql = """
        DELETE FROM users
        WHERE user_id = @userId AND role = 'Standard';
        """;

        await using var deleteCmd = new NpgsqlCommand(deleteSql, conn);
        deleteCmd.Parameters.AddWithValue("userId", targetUserId);
        int deleted = await deleteCmd.ExecuteNonQueryAsync(ct);

        return deleted > 0 ? (true, null) : (false, "Could not delete user.");
    }
    // /////////////////////////////////////////////////////////////
}