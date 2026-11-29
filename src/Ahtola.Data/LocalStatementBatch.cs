using System.Data;
using System.Data.Common;

namespace Ahtola;

/// <summary>
/// A batch in flight that the owning command can cancel or dispose without knowing whether it is
/// a public <see cref="AhtolaBatch"/> or a <see cref="LocalStatementBatch"/>.
/// </summary>
/// <remarks>
/// Holding a field of this interface type, rather than of <see cref="AhtolaBatch"/>, keeps a command's
/// ordinary methods (<c>Cancel</c>, <c>Dispose</c>, reader close) from referencing
/// <see cref="DbBatch"/>. Some ahead-of-time WebAssembly runtimes (NetWasm) ship no
/// <see cref="DbBatch"/>, and on them a method that references a missing type throws
/// <see cref="TypeLoadException"/> as soon as it is called.
/// </remarks>
internal interface IAhtolaBatchExecution : IDisposable
{
    void Cancel();
}

/// <summary>
/// One statement of a <see cref="LocalStatementBatch"/>: its SQL, its bound parameters, and where to
/// report its affected-row count.
/// </summary>
internal sealed class LocalBatchStatement
{
    internal LocalBatchStatement(string commandText, AhtolaParameterCollection parameters, Action<int>? setRecordsAffected = null)
    {
        CommandText = commandText;
        Parameters = parameters;
        SetRecordsAffected = setRecordsAffected ?? (static _ => { });
    }

    internal string CommandText { get; }

    internal AhtolaParameterCollection Parameters { get; }

    internal Action<int> SetRecordsAffected { get; }
}

/// <summary>
/// Runs a sequence of statements on a local (embedded or replica) <see cref="AhtolaConnection"/>
/// through <see cref="SequentialBatchExecutor"/>, without deriving from <see cref="DbBatch"/>.
/// </summary>
/// <remarks>
/// <see cref="AhtolaBatch"/> delegates its local execution here, and the
/// <c>Microsoft.Data.Sqlite</c>-compatible facade uses it directly for multi-statement command text,
/// so that path works on runtimes without <see cref="DbBatch"/>. Remote (Hrana) batches still go
/// through <see cref="AhtolaBatch"/> because the remote protocol carries per-command conditions.
/// </remarks>
internal sealed class LocalStatementBatch : IAhtolaBatchExecution
{
    private readonly object _executionSync = new();
    private BatchExecutionControl? _activeExecution;
    private bool _disposed;

    internal bool IsDisposed
    {
        get
        {
            lock (_executionSync)
                return _disposed;
        }
    }

    public void Cancel()
    {
        BatchExecutionControl? execution;
        lock (_executionSync)
            execution = _activeExecution;

        execution?.Cancel();
    }

    public void Dispose()
    {
        BatchExecutionControl? execution;
        lock (_executionSync)
        {
            if (_disposed)
                return;

            _disposed = true;
            execution = _activeExecution;
        }

        execution?.Cancel();
    }

    internal DbDataReader ExecuteReader(
        AhtolaConnection connection,
        IReadOnlyList<LocalBatchStatement> statements,
        int timeout,
        CommandBehavior behavior)
    {
        var (commands, execution) = CreateExecution(connection, statements, timeout, CancellationToken.None);
        return SequentialBatchExecutor.ExecuteReader(commands, execution, behavior);
    }

    internal async Task<DbDataReader> ExecuteReaderAsync(
        AhtolaConnection connection,
        IReadOnlyList<LocalBatchStatement> statements,
        int timeout,
        CommandBehavior behavior,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (commands, execution) = CreateExecution(connection, statements, timeout, cancellationToken);
        return await SequentialBatchExecutor
            .ExecuteReaderAsync(commands, execution, behavior)
            .ConfigureAwait(false);
    }

    internal int ExecuteNonQuery(
        AhtolaConnection connection,
        IReadOnlyList<LocalBatchStatement> statements,
        int timeout)
    {
        var (commands, execution) = CreateExecution(connection, statements, timeout, CancellationToken.None);
        return SequentialBatchExecutor.ExecuteNonQuery(commands, execution);
    }

    internal async Task<int> ExecuteNonQueryAsync(
        AhtolaConnection connection,
        IReadOnlyList<LocalBatchStatement> statements,
        int timeout,
        CancellationToken cancellationToken)
    {
        var (commands, execution) = CreateExecution(connection, statements, timeout, cancellationToken);
        return await SequentialBatchExecutor
            .ExecuteNonQueryAsync(commands, execution)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Validates the connection-level preconditions for running statements locally, including the
    /// per-statement capability check that <see cref="AhtolaBatch"/> applies. Callers that already
    /// validated (as <see cref="AhtolaBatch"/> does) skip this.
    /// </summary>
    internal void ValidateLocal(AhtolaConnection connection, IReadOnlyList<LocalBatchStatement> statements)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("Ahtola database is closed.");
        if (connection.IsRemote)
            throw new NotSupportedException("Local statement batches cannot run on a remote connection.");
        // AhtolaBatch binds the connection's transaction at construction and checks it the same way.
        if (connection.Transaction is { } transaction)
        {
            if (transaction.IsCompleted)
                throw new InvalidOperationException("The transaction associated with this batch has completed.");
            transaction.ThrowIfFaulted();
        }
        if (statements.Count == 0)
            throw new InvalidOperationException("Batch must contain at least one command.");

        foreach (var statement in statements)
        {
            if (string.IsNullOrWhiteSpace(statement.CommandText))
                throw new InvalidOperationException("Batch command text must be set before executing a batch.");
            connection.ValidateCommandCapabilities(statement.CommandText);
        }
    }

    private (
        IReadOnlyList<SequentialBatchCommand> Commands,
        BatchExecutionControl Execution) CreateExecution(
        AhtolaConnection connection,
        IReadOnlyList<LocalBatchStatement> statements,
        int timeout,
        CancellationToken cancellationToken)
    {
        var execution = BeginExecution(cancellationToken);
        try
        {
            return (CreateCommands(connection, statements, timeout), execution);
        }
        catch
        {
            execution.Dispose();
            throw;
        }
    }

    private static List<SequentialBatchCommand> CreateCommands(
        AhtolaConnection connection,
        IReadOnlyList<LocalBatchStatement> statements,
        int timeout)
    {
        var commands = new List<SequentialBatchCommand>(statements.Count);
        try
        {
            foreach (var statement in statements)
            {
                var command = new AhtolaCommand(connection)
                {
                    CommandText = statement.CommandText,
                    CommandTimeout = timeout,
                };
                CopyParameters(statement.Parameters, command.Parameters);
                commands.Add(new SequentialBatchCommand(
                    command,
                    statement.SetRecordsAffected,
                    () => connection.Transaction));
            }

            return commands;
        }
        catch
        {
            foreach (var command in commands)
                command.Dispose();
            throw;
        }
    }

    private BatchExecutionControl BeginExecution(CancellationToken cancellationToken)
    {
        lock (_executionSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeExecution is not null)
                throw new InvalidOperationException("The batch is already executing.");

            var execution = new BatchExecutionControl(cancellationToken, EndExecution);
            _activeExecution = execution;
            return execution;
        }
    }

    private void EndExecution(BatchExecutionControl execution)
    {
        lock (_executionSync)
        {
            if (ReferenceEquals(_activeExecution, execution))
                _activeExecution = null;
        }
    }

    private static void CopyParameters(
        AhtolaParameterCollection source,
        AhtolaParameterCollection destination)
    {
        foreach (AhtolaParameter parameter in source)
        {
            destination.Add(new AhtolaParameter
            {
                ParameterName = parameter.ParameterName,
                DbType = parameter.DbType,
                Direction = parameter.Direction,
                IsNullable = parameter.IsNullable,
                SourceColumn = parameter.SourceColumn,
                SourceColumnNullMapping = parameter.SourceColumnNullMapping,
                Size = parameter.Size,
                Value = SnapshotValue(parameter.Value),
            });
        }
    }

    private static object? SnapshotValue(object? value)
        => value switch
        {
            byte[] bytes => bytes.ToArray(),
            Memory<byte> memory => memory.ToArray(),
            ReadOnlyMemory<byte> memory => memory.ToArray(),
            _ => value,
        };
}
