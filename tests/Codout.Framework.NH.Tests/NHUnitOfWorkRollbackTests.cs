using FluentAssertions;
using NHibernate;
using Xunit;

namespace Codout.Framework.NH.Tests;

/// <summary>
/// O rollback que segue uma falha não pode substituir a causa. O banco desfaz a transação por conta
/// própria (no SQL Server, a vítima de deadlock); aqui isso é provocado encerrando a
/// <c>DbTransaction</c> por baixo do <c>ITransaction</c> do NHibernate.
/// </summary>
[Collection("NH")]
public class NHUnitOfWorkRollbackTests(NHSqliteFixture fixture)
{
    private readonly NHSqliteFixture _fixture = Reset(fixture);

    private static NHSqliteFixture Reset(NHSqliteFixture fixture)
    {
        fixture.ResetDatabase();
        return fixture;
    }

    private int CountWidgets()
    {
        using var session = _fixture.OpenSession();
        return session.Query<Widget>().Count();
    }

    private static void DesfazerPeloBanco(ISession session)
    {
        using var command = session.Connection.CreateCommand();
        session.GetCurrentTransaction()!.Enlist(command);
        command.Transaction!.Rollback();
    }

    [Fact]
    public void Controle_OTransactionDoNHibernate_LancaQuandoOBancoJaDesfez()
    {
        using var session = _fixture.OpenSession();
        using var transaction = session.BeginTransaction();
        DesfazerPeloBanco(session);

        var act = () => transaction.Rollback();

        act.Should().Throw<TransactionException>().Which.InnerException.Should().BeNull();
    }

    [Fact]
    public void Rollback_QuandoOBancoJaDesfez_NaoLanca_EPermiteNovaTransacao()
    {
        using var uow = new NHUnitOfWork(_fixture.OpenSession());
        uow.BeginTransaction();
        DesfazerPeloBanco(uow.Session);

        uow.Invoking(x => x.Rollback()).Should().NotThrow();

        uow.BeginTransaction();
        uow.Session.Save(new Widget { Name = "Depois", Stock = 1 });
        uow.Commit();
        CountWidgets().Should().Be(1);
    }

    [Fact]
    public async Task RollbackAsync_QuandoOBancoJaDesfez_NaoLanca()
    {
        await using var uow = new NHUnitOfWork(_fixture.OpenSession());
        await uow.BeginTransactionAsync();
        DesfazerPeloBanco(uow.Session);

        await uow.Invoking(x => x.RollbackAsync()).Should().NotThrowAsync();
    }

    [Fact]
    public void InTransaction_QuandoOBancoJaDesfez_SobeAExcecaoOriginal()
    {
        using var uow = new NHUnitOfWork(_fixture.OpenSession());
        var original = new InvalidOperationException("causa");

        var act = () => uow.InTransaction<Widget>(() =>
        {
            DesfazerPeloBanco(uow.Session);
            throw original;
        });

        act.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(original);
    }

    [Fact]
    public async Task InTransactionAsync_QuandoOBancoJaDesfez_SobeAExcecaoOriginal()
    {
        await using var uow = new NHUnitOfWork(_fixture.OpenSession());
        var original = new InvalidOperationException("causa");

        var act = () => uow.InTransactionAsync<Widget>(() =>
        {
            DesfazerPeloBanco(uow.Session);
            throw original;
        });

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(original);
    }

    [Fact]
    public async Task CommitAsync_Cancelado_DesfazEPermiteNovaTransacao()
    {
        await using var uow = new NHUnitOfWork(_fixture.OpenSession());
        await uow.BeginTransactionAsync();
        await uow.Session.SaveAsync(new Widget { Name = "Cancelado", Stock = 1 });
        using var cancelado = new CancellationTokenSource();
        await cancelado.CancelAsync();

        await uow.Invoking(x => x.CommitAsync(cancelado.Token)).Should().ThrowAsync<OperationCanceledException>();

        CountWidgets().Should().Be(0);
        await uow.Invoking(x => x.BeginTransactionAsync()).Should().NotThrowAsync();
    }
}
