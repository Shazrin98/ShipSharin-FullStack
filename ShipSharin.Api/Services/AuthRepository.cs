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

// ////////////////////////////////////////////////////////////////////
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
}