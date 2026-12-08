using Npgsql;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;

namespace OpenShock.Common.Tests.OpenShockDb;

public sealed class OpenShockReadContextTests
{
    private const string Write = "Host=rw;Database=openshock;Username=u;Application Name=API";

    [Test]
    public async Task BuildConnectionString_NoReadConn_UsesConnReadOnly()
    {
        var builder = new NpgsqlConnectionStringBuilder(OpenShockReadContext.BuildConnectionString(new DatabaseOptions { Conn = Write }));

        await Assert.That(builder.Host).IsEqualTo("rw");
        await Assert.That(builder.Options).IsEqualTo("-c default_transaction_read_only=on");
        // Its own pool name, not merged with the read-write pool's metrics
        await Assert.That(builder.ApplicationName).IsEqualTo("API-read");
    }

    [Test]
    public async Task BuildConnectionString_ReadConn_KeepsItsOptionsAndApplicationName()
    {
        var options = new DatabaseOptions
        {
            Conn = Write,
            ReadConn = "Host=r;Database=openshock;Username=u;Application Name=Reader;Options=-c statement_timeout=5000"
        };

        var builder = new NpgsqlConnectionStringBuilder(OpenShockReadContext.BuildConnectionString(options));

        await Assert.That(builder.Host).IsEqualTo("r");
        await Assert.That(builder.Options).IsEqualTo("-c statement_timeout=5000 -c default_transaction_read_only=on");
        await Assert.That(builder.ApplicationName).IsEqualTo("Reader");
    }

    [Test]
    public async Task BuildConnectionString_ReadWriteTarget_BecomesPrimary()
    {
        // read-write demands default_transaction_read_only=off, which the read context turns on
        var options = new DatabaseOptions { Conn = "Host=a,b;Database=openshock;Username=u;Target Session Attributes=read-write" };

        var builder = new NpgsqlConnectionStringBuilder(OpenShockReadContext.BuildConnectionString(options));

        await Assert.That(builder.TargetSessionAttributes).IsEqualTo("primary");
        await Assert.That(builder.Options).IsEqualTo("-c default_transaction_read_only=on");
    }

    [Test]
    public async Task BuildConnectionString_OtherTarget_IsKept()
    {
        var options = new DatabaseOptions
        {
            Conn = Write,
            ReadConn = "Host=a,b;Database=openshock;Username=u;Target Session Attributes=prefer-standby"
        };

        var builder = new NpgsqlConnectionStringBuilder(OpenShockReadContext.BuildConnectionString(options));

        await Assert.That(builder.TargetSessionAttributes).IsEqualTo("prefer-standby");
    }

    [Test]
    public async Task EffectiveMigrationConn_FallsBackToConn()
    {
        await Assert.That(new DatabaseOptions { Conn = Write }.EffectiveMigrationConn).IsEqualTo(Write);
        await Assert.That(new DatabaseOptions { Conn = Write, MigrationConn = "Host=direct" }.EffectiveMigrationConn).IsEqualTo("Host=direct");
    }
}
