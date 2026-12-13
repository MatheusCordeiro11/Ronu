using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL;

namespace Ronu.Api.Data;

/// <summary>
/// Tenta de novo as operações no banco que falham por um erro passageiro (o PostgreSQL Flexible reiniciando na
/// manutenção do Azure, uma conexão que caiu), em vez de devolver 500 na primeira falha. A queda de 29/10/2026, um 500
/// de 10 minutos na madrugada, teve essa cara.
///
/// Por que não o EnableRetryOnFailure puro: com ele, o EF Core recusa toda transação aberta à mão
/// (BeginTransaction) fora de uma execution strategy, e a API tem várias (exclusão de conta, redefinição de senha,
/// dieta com a meta, casa). Envolver cada uma exigiria reescrever esses fluxos para poderem rodar de novo do zero.
/// Aqui, dentro de uma transação aberta à mão, a operação roda uma vez só, sem nova tentativa: o mesmo comportamento
/// de antes desta classe. Fora dela (a grande maioria das leituras e dos SaveChanges), vale a nova tentativa.
/// </summary>
public class EstrategiaRetryForaDeTransacao : NpgsqlRetryingExecutionStrategy
{
    // 3 novas tentativas, com espera crescente de até 10 s entre elas: cabe com folga nos 230 s do App Service e
    // cobre um reinício curto do banco. Uma queda mais longa que isso continua virando erro, como antes.
    public const int MaximoTentativas = 3;
    public static readonly TimeSpan EsperaMaxima = TimeSpan.FromSeconds(10);

    public EstrategiaRetryForaDeTransacao(ExecutionStrategyDependencies dependencies)
        : base(dependencies, MaximoTentativas, EsperaMaxima, errorCodesToAdd: null)
    {
    }

    private bool DentroDeTransacao => Dependencies.CurrentContext.Context.Database.CurrentTransaction is not null;

    public override TResult Execute<TState, TResult>(
        TState state,
        Func<DbContext, TState, TResult> operation,
        Func<DbContext, TState, ExecutionResult<TResult>>? verifySucceeded)
    {
        if (DentroDeTransacao)
        {
            return operation(Dependencies.CurrentContext.Context, state);
        }

        return base.Execute(state, operation, verifySucceeded);
    }

    public override Task<TResult> ExecuteAsync<TState, TResult>(
        TState state,
        Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
        Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
        CancellationToken cancellationToken = default)
    {
        if (DentroDeTransacao)
        {
            return operation(Dependencies.CurrentContext.Context, state, cancellationToken);
        }

        return base.ExecuteAsync(state, operation, verifySucceeded, cancellationToken);
    }
}
