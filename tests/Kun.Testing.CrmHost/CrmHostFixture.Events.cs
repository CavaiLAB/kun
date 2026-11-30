using Npgsql;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected async Task<long> OutboxCount() => await Scalar("SELECT count(*) FROM plugin_qian_sample_crm.outbox_messages");

    private protected async Task<long> Scalar(string sql)
    {
        await using var connection = new NpgsqlConnection(postgres.ConnectionString); await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
