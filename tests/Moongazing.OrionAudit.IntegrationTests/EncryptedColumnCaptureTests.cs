using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moongazing.OrionAudit;

namespace Moongazing.OrionAudit.IntegrationTests
{

/// <summary>
/// Regression cover for encrypted columns leaking into the audit trail. OrionVault encrypts in a
/// value converter, so the change tracker still holds plaintext when the interceptor reads it; an
/// audited entity with an encrypted column used to have that plaintext written to
/// <c>OrionAudit_Log</c> (and to the capture queue in async mode). The tests mark properties both
/// ways OrionVault does - the <c>OrionVault:Encrypted</c> annotation that <c>IsEncrypted()</c> sets,
/// and an <c>[Encrypted]</c> attribute, which leaves no annotation on the model - and take no
/// dependency on the package.
/// </summary>
public class EncryptedColumnCaptureTests
{
    private const string FirstSecret = "PLAINTEXT-NATIONAL-ID-1";
    private const string SecondSecret = "PLAINTEXT-NATIONAL-ID-2";
    private const string AttributeSecret = "PLAINTEXT-PHONE-VIA-ATTRIBUTE";

    [Auditable]
    public sealed class Customer
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "";
        public string NationalId { get; set; } = "";

        // Marked the attribute way only: nothing in OnModelCreating touches it.
        [Moongazing.OrionVault.EntityFrameworkCore.Encrypted]
        public string Phone { get; set; } = "";

        [HashedAudit]
        public string TaxNumber { get; set; } = "";
    }

    private sealed class VaultDb : DbContext
    {
        public DbSet<Customer> Customers => Set<Customer>();
        public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
        public VaultDb(DbContextOptions<VaultDb> options) : base(options) { }
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.HasKey(c => c.Id);
                Encrypt(b.Property(c => c.NationalId));
                Encrypt(b.Property(c => c.TaxNumber));
            });
            modelBuilder.ApplyOrionAuditConfigurations();
        }

        // Stand-in for OrionVault's IsEncrypted(): same annotation, and a converter so the
        // entity's own column really does hold something other than the plaintext.
        private static void Encrypt(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<string> property)
            => property
                .HasAnnotation("OrionVault:Encrypted", true)
                .HasConversion(
                    v => Encoding.UTF8.GetBytes(v).Select(b => (byte)(b ^ 0x5A)).ToArray(),
                    v => Encoding.UTF8.GetString(v.Select(b => (byte)(b ^ 0x5A)).ToArray()));
    }

    private static async Task<(ServiceProvider Sp, SqliteConnection Conn)> BuildAsync(bool asyncCapture)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOrionAudit<VaultDb>(o =>
        {
            o.Audit<Customer>();
            if (asyncCapture)
            {
                o.UseAsyncCapture();
            }
        });
        services.AddSingleton(connection);
        services.AddDbContext<VaultDb>((sp, o) =>
            o.UseSqlite(sp.GetRequiredService<SqliteConnection>()).UseOrionAudit(sp));
        var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<VaultDb>().Database.EnsureCreatedAsync();
        }
        return (provider, connection);
    }

    /// <summary>Every text value in every table, so a leak cannot hide in a column the test forgot.</summary>
    private static async Task<string> DumpTextAsync(SqliteConnection connection)
    {
        var tables = new List<string>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var dump = new StringBuilder();
        foreach (var table in tables)
        {
            await using var select = connection.CreateCommand();
            select.CommandText = $"SELECT * FROM \"{table}\"";
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    dump.Append(table).Append('.').Append(reader.GetName(i)).Append('=')
                        .AppendLine(reader.GetValue(i) is byte[] bytes ? Encoding.UTF8.GetString(bytes) : reader.GetValue(i).ToString());
                }
            }
        }
        return dump.ToString();
    }

    private static async Task InsertUpdateDeleteAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<VaultDb>();
        var customer = new Customer { Name = "Ada", NationalId = FirstSecret, Phone = AttributeSecret, TaxNumber = "TAX-1" };
        ctx.Customers.Add(customer);
        await ctx.SaveChangesAsync();

        customer.NationalId = SecondSecret;
        await ctx.SaveChangesAsync();

        ctx.Customers.Remove(customer);
        await ctx.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncryptedColumn_PlaintextIsNeverStored(bool asyncCapture)
    {
        var (provider, connection) = await BuildAsync(asyncCapture);
        await using var _p = provider;
        await using var _c = connection;

        await InsertUpdateDeleteAsync(provider);

        var dump = await DumpTextAsync(connection);
        Assert.DoesNotContain(FirstSecret, dump, StringComparison.Ordinal);
        Assert.DoesNotContain(SecondSecret, dump, StringComparison.Ordinal);
        Assert.DoesNotContain(AttributeSecret, dump, StringComparison.Ordinal);
        // The rows were written and the column is accounted for, not silently dropped.
        Assert.Contains("NationalId", dump, StringComparison.Ordinal);
        // The marker is "<redacted>"; System.Text.Json escapes the angle brackets on the way out.
        Assert.Contains("redacted", dump, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EncryptedColumn_ExplicitRuleAndPlainColumnsAreUnchanged()
    {
        var (provider, connection) = await BuildAsync(asyncCapture: false);
        await using var _p = provider;
        await using var _c = connection;

        await using (var scope = provider.CreateAsyncScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<VaultDb>();
            ctx.Customers.Add(new Customer { Name = "Ada", NationalId = FirstSecret, TaxNumber = "TAX-1" });
            await ctx.SaveChangesAsync();
        }

        await using var read = provider.CreateAsyncScope();
        var diff = (await read.ServiceProvider.GetRequiredService<VaultDb>().AuditLogs.SingleAsync()).Diff;

        Assert.Contains("\"value\":\"Ada\"", diff, StringComparison.Ordinal);
        // [HashedAudit] is an explicit choice and still hashes the real value: SHA-256("TAX-1").
        var expectedHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("TAX-1")));
        Assert.Contains(expectedHash, diff, StringComparison.Ordinal);
    }
}
}

namespace Moongazing.OrionVault.EntityFrameworkCore
{
    /// <summary>
    /// Stand-in for OrionVault's attribute, declared under its real full name because that name is
    /// what the capture path matches on.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class EncryptedAttribute : Attribute;
}
