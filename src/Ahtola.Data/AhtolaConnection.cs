using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Ahtola.Core;
using Ahtola.Core.Storage;

namespace Ahtola;

public class AhtolaConnection :
    DbConnection,
    ILocalReaderConnection,
    IManagedSchemaConnection,
    IAsyncExecutionConnection,
    IBrowserSynchronousExecutionPolicy
{
    internal const int AutomaticSyncMaximumAttempts = 3;
    // Test-only transport seam. Production callers continue to use the default HttpClient transport.
    internal static Func<HttpMessageHandler?>? RemoteMessageHandlerFactory { get; set; }

    // Test-only seam for the Hrana WebSocket transport. Production callers use ClientWebSocket.
    internal static Func<IAhtolaWebSocketConnector?>? RemoteWebSocketConnectorFactory { get; set; }

    private AhtolaNativeDatabase? _nativeDatabase;
    private AhtolaReplicaDatabase? _replicaDatabase;
    private ManagedReplicaConnectionHost? _managedReplicaHost;
    private bool _managedReplicaCustomTypes;
    private IManagedDatabaseAdapter? _managedDatabase;
    private readonly IManagedDatabaseFactory? _managedDatabaseFactory;
    private ManagedConnectionPoolLease? _managedPoolLease;
    private ManagedConnectionPoolKey? _managedPoolKey;
    private AhtolaRemoteClient? _remoteClient;
    private AhtolaConnectionOptions _connectionOptions;
    private AhtolaReplicaOptions? _replicaOptions;
    private HttpMessageHandler? _ownedReplicaHttpHandler;
    private readonly object _automaticSyncLock = new();
    private ManagedReplicaAutomaticSyncCoordinator? _automaticSyncCoordinator;
    private AhtolaAutomaticSyncStatus _automaticSyncStatus = AhtolaAutomaticSyncStatus.Stopped;
    private readonly System.Collections.Concurrent.ConcurrentQueue<AhtolaAutomaticSyncStatus> _automaticSyncNotifications = new();
    private int _automaticSyncNotificationDrainScheduled;
    private Func<CancellationToken, ValueTask<string?>>? _authTokenProvider;
    private AhtolaEncryptionFileSystem? _managedEncryptionFileSystem;
    private AhtolaPageCodecFileSystem? _managedPageCodecFileSystem;
    private IPageCodec? _pageCodec;
    private bool _disposed;
    private bool _readUncommitted;
    private bool _managedSharedMemory;
    private bool _remoteTransactionActive;
    private bool _managedReadOnly;
    private readonly HashSet<IConnectionOwnedReader> _openReaders = [];
    private readonly object _readerLock = new();
    private readonly HashSet<AhtolaCommand> _openCommands = [];
    private readonly object _commandLock = new();
    private AhtolaTransaction? _transaction;

    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionOptions.GetConnectionString();
        set
        {
            if (_managedDatabaseFactory is not null)
            {
                throw new InvalidOperationException(
                    "Connections created by a browser data source cannot replace its connection string.");
            }
            if (State == ConnectionState.Open)
                throw new InvalidOperationException("ConnectionString cannot be set while the connection is open.");

            _connectionOptions = AhtolaConnectionOptions.Parse(value ?? string.Empty);
            _managedPoolKey = null;
            _replicaOptions = null;
        }
    }

    public override string Database => "main";

    public override string DataSource => _connectionOptions["Data Source"] ?? "";

    public override string ServerVersion => typeof(AhtolaConnection).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    public override ConnectionState State => _nativeDatabase is not null || _managedDatabase is not null || _remoteClient is not null
        ? ConnectionState.Open
        : ConnectionState.Closed;

    public AhtolaConnectionCapabilities Capabilities
        => AhtolaConnectionCapabilities.ForAhtola(
            _connectionOptions,
            replicaSupportsSync: _connectionOptions.IsReplica);

    public override bool CanCreateBatch => Capabilities.CanCreateBatch;

    /// <summary>
    /// Optional external page codec applied to managed local databases opened by
    /// this connection. Must be set before <see cref="Open"/> and cannot be combined
    /// with built-in encryption options. The codec is not owned by the connection.
    /// </summary>
    public IPageCodec? PageCodec
    {
        get => _pageCodec;
        set
        {
            if (_managedDatabaseFactory is not null)
            {
                throw new InvalidOperationException(
                    "Connections created by a browser data source cannot replace its page codec.");
            }
            if (State == ConnectionState.Open)
                throw new InvalidOperationException("PageCodec cannot be set while the connection is open.");
            if (value is not null)
                PageCodecId.ValidateNonZero(value.CodecId);
            _pageCodec = value;
        }
    }

    /// <summary>
    /// Optional bearer-token provider for remote Hrana and embedded-replica connections, the
    /// counterpart of Turso's serverless <c>Builder::with_auth_token_fn</c>. When set it takes
    /// precedence over the <c>Auth Token</c> keyword and is invoked before every HTTP request
    /// (and before every Hrana WebSocket connection handshake), so a rotated token takes effect
    /// on the next request without reopening the connection. A <see langword="null"/> or blank
    /// result sends no token. Must be set before <see cref="Open"/>; the provider must not call
    /// back into this connection.
    /// </summary>
    /// <remarks>
    /// For a connection created by <see cref="CreateReplica"/>, configure
    /// <see cref="AhtolaReplicaOptions.AuthTokenProvider"/> instead.
    /// </remarks>
    public Func<CancellationToken, ValueTask<string?>>? AuthTokenProvider
    {
        get => _authTokenProvider ?? _replicaOptions?.AuthTokenProvider;
        set
        {
            if (State == ConnectionState.Open)
                throw new InvalidOperationException("AuthTokenProvider cannot be set while the connection is open.");
            if (_replicaOptions is not null)
            {
                throw new InvalidOperationException(
                    "Connections created by CreateReplica take their token provider from AhtolaReplicaOptions.AuthTokenProvider.");
            }

            _authTokenProvider = value;
        }
    }

    /// <summary>
    /// Gets the current status of the managed embedded-replica automatic synchronization loop
    /// started by <c>Sync Interval</c>. <see cref="AhtolaAutomaticSyncStatus.Stopped"/> when no
    /// loop runs; after the loop stops, the last success/failure details are preserved.
    /// </summary>
    public AhtolaAutomaticSyncStatus AutomaticSyncStatus
        => Volatile.Read(ref _automaticSyncCoordinator)?.Status ?? Volatile.Read(ref _automaticSyncStatus);

    /// <summary>
    /// Raised, on a thread-pool thread and in publication order, whenever
    /// <see cref="AutomaticSyncStatus"/> changes, so background synchronization failures are
    /// observable before <see cref="Close"/> rethrows them. Exceptions thrown by handlers are
    /// ignored and never stop synchronization.
    /// </summary>
    public event EventHandler<AhtolaAutomaticSyncStatusChangedEventArgs>? AutomaticSyncStatusChanged;

    protected override DbProviderFactory DbProviderFactory => AhtolaFactory.Instance;

    public AhtolaConnection() : this("")
    {
    }

    public AhtolaConnection(string connectionString)
    {
        _connectionOptions = AhtolaConnectionOptions.Parse(connectionString);
    }

    internal AhtolaConnection(string connectionString, AhtolaRemoteClient remoteClient)
        : this(connectionString)
    {
        _remoteClient = remoteClient ?? throw new ArgumentNullException(nameof(remoteClient));
        _remoteClient.BinaryGuid = _connectionOptions.BinaryGuid;
    }

    internal AhtolaConnection(
        string connectionString,
        IManagedDatabaseFactory managedDatabaseFactory)
        : this(connectionString)
    {
        _managedDatabaseFactory = managedDatabaseFactory
            ?? throw new ArgumentNullException(nameof(managedDatabaseFactory));
    }

    internal AhtolaConnection(IManagedDatabaseAdapter managedDatabase)
        : this("")
    {
        _managedDatabase = managedDatabase ?? throw new ArgumentNullException(nameof(managedDatabase));
    }

    /// <summary>
    /// Creates a connection configured as an embedded replica.
    /// </summary>
    /// <param name="replicaOptions">The embedded replica configuration.</param>
    public static AhtolaConnection CreateReplica(AhtolaReplicaOptions replicaOptions)
    {
        ArgumentNullException.ThrowIfNull(replicaOptions);
        replicaOptions.Validate();
        var ownedHttpHandler = replicaOptions.HttpPolicy.ClaimMessageHandlerOwnership();
        var connectionReplicaOptions = replicaOptions.CloneForConnection();
        return new AhtolaConnection
        {
            _replicaOptions = connectionReplicaOptions,
            _connectionOptions = AhtolaConnectionOptions.FromReplica(connectionReplicaOptions),
            _ownedReplicaHttpHandler = ownedHttpHandler,
        };
    }

    public override void Open()
    {
        if (_managedDatabaseFactory is not null)
        {
            throw new PlatformNotSupportedException(
                "Synchronous Open is not supported by the browser database source. Use OpenAsync.");
        }
        ValidateCanOpen();
        OpenCore();
    }

    public override Task OpenAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        if (_managedDatabaseFactory is not null)
        {
            ValidateCanOpen();
            return OpenManagedFactoryAsync(cancellationToken);
        }

        if (_connectionOptions.IsRemote && _connectionOptions.IsReplica)
        {
            ValidateCanOpen();
            return OpenRemoteReplicaAsync(GetReplicaOptions(), cancellationToken);
        }

        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Open();
                if (!cancellationToken.IsCancellationRequested)
                    return;

                Close();
                cancellationToken.ThrowIfCancellationRequested();
            },
            CancellationToken.None);
    }

    private async Task OpenManagedFactoryAsync(CancellationToken cancellationToken)
    {
        IManagedDatabaseAdapter? database = null;
        try
        {
            database = await _managedDatabaseFactory!
                .OpenDatabaseAsync(cancellationToken)
                .ConfigureAwait(false);
            _ = await database.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _managedDatabase = database;
            _managedReadOnly = _managedDatabaseFactory.IsReadOnly;
            _managedSharedMemory = _managedDatabaseFactory.IsSharedMemory;
            try
            {
                await ApplyManagedConnectionOptionsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _managedDatabase = null;
                _managedReadOnly = false;
                _managedSharedMemory = false;
                throw;
            }

            database = null;
        }
        finally
        {
            if (database is not null)
                await database.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static void ClearAllPools() => ManagedConnectionPool.ClearAll();

    public static void ClearPool(AhtolaConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection._managedPoolKey is { } key
            || connection._connectionOptions.TryGetManagedPoolKey(out key))
        {
            ManagedConnectionPool.Clear(key);
        }
    }

    public override void Close()
    {
        if (_managedDatabaseFactory is not null
            && _managedDatabase is not null
            && !AllowsSynchronousTeardown)
        {
            throw new PlatformNotSupportedException(
                _managedDatabaseFactory.SupportsSynchronousReads
                    ? "Synchronous Close cannot persist pending browser database mutations. Use CloseAsync."
                    : "Synchronous Close is not supported by the browser database source. Use CloseAsync.");
        }

        _replicaOptions?.ThrowIfApplicationHttpReentrant(closing: true);
        var automaticSyncError = StopAutomaticManagedReplicaSync();
        if (_remoteClient is not null)
        {
            try
            {
                _transaction?.Dispose();
            }
            finally
            {
                CloseRemote();
                _transaction = null;
            }
            if (automaticSyncError is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(automaticSyncError).Throw();
            return;
        }

        _replicaDatabase?.EnsureCanClose();
        var cancellationError = _replicaDatabase?.CancelPendingOperationsForClose();
        try
        {
            var nativeDatabase = _nativeDatabase;
            var managedReplicaHost = _managedReplicaHost;
            var managedDatabase = _managedDatabase;
            var managedPoolLease = _managedPoolLease;
            var managedEncryptionFileSystem = _managedEncryptionFileSystem;
            var managedPageCodecFileSystem = _managedPageCodecFileSystem;
            var reusable = false;
            try
            {
                CloseOpenReaders();
                _transaction?.Dispose();
                ResetOpenCommands();
                reusable = true;
            }
            finally
            {
                _nativeDatabase = null;
                _replicaDatabase = null;
                _managedReplicaHost = null;
                _managedReplicaCustomTypes = false;
                _managedDatabase = null;
                _managedPoolLease = null;
                _managedEncryptionFileSystem = null;
                _managedPageCodecFileSystem = null;
                try
                {
                    nativeDatabase?.Dispose();
                }
                finally
                {
                    try
                    {
                        if (managedPoolLease is not null)
                            managedPoolLease.Release(reusable);
                        else if (managedReplicaHost is not null)
                        {
                            managedReplicaHost.DetachConnection(this);
                            managedReplicaHost.Dispose();
                        }
                        else
                            managedDatabase?.Dispose();
                    }
                    finally
                    {
                        managedEncryptionFileSystem?.Dispose();
                        managedPageCodecFileSystem?.Dispose();
                        _readUncommitted = false;
                        _managedSharedMemory = false;
                        _managedReadOnly = false;
                        _transaction = null;
                    }
                }
            }
        }
        catch (Exception cleanupError) when (cancellationError is not null || automaticSyncError is not null)
        {
            var errors = new List<Exception>();
            if (automaticSyncError is not null)
                errors.Add(automaticSyncError);
            if (cancellationError is not null)
                errors.Add(cancellationError);
            errors.Add(cleanupError);
            throw new AggregateException(
                "Embedded replica background synchronization, cancellation, and connection cleanup failed.",
                errors);
        }

        if (automaticSyncError is not null && cancellationError is not null)
        {
            throw new AggregateException(
                "Embedded replica background synchronization and cancellation both failed.",
                automaticSyncError,
                cancellationError);
        }
        if (automaticSyncError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(automaticSyncError).Throw();
        if (cancellationError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancellationError).Throw();
    }

    public override Task CloseAsync()
        => _managedDatabaseFactory is null
            ? base.CloseAsync()
            : CloseManagedFactoryAsync();

    private async Task CloseManagedFactoryAsync()
    {
        var database = _managedDatabase;
        if (database is null)
            return;

        Exception? cleanupError = null;
        try
        {
            if (_transaction is { IsCompleted: false } transaction)
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            if (_transaction is not null)
                await _transaction.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cleanupError = exception;
        }
        try
        {
            await CloseOpenReadersAsync().ConfigureAwait(false);
            ResetOpenCommands();
        }
        catch (Exception exception)
        {
            cleanupError = CombineDisposalErrors(cleanupError, exception);
        }
        finally
        {
            _managedDatabase = null;
            _transaction = null;
            _readUncommitted = false;
            _managedReadOnly = false;
            try
            {
                await database.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanupError = CombineDisposalErrors(cleanupError, exception);
            }
        }

        if (cleanupError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupError).Throw();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing
            && !_disposed
            && _managedDatabaseFactory is not null
            && State != ConnectionState.Closed
            && !AllowsSynchronousTeardown)
        {
            throw new PlatformNotSupportedException(
                _managedDatabaseFactory.SupportsSynchronousReads
                    ? "Synchronous disposal cannot persist pending browser database mutations. Use DisposeAsync."
                    : "Synchronous disposal is not supported by the browser database source. Use DisposeAsync.");
        }

        if (!disposing || _disposed)
        {
            _disposed = true;
            base.Dispose(disposing);
            return;
        }

        Exception? disposalError = null;
        try
        {
            Close();
        }
        catch (Exception exception)
        {
            if (State != ConnectionState.Closed)
                throw;
            disposalError = exception;
        }

        _disposed = true;
        var ownedReplicaHttpHandler = _ownedReplicaHttpHandler;
        _ownedReplicaHttpHandler = null;
        try
        {
            ownedReplicaHttpHandler?.Dispose();
        }
        catch (Exception exception)
        {
            disposalError = CombineDisposalErrors(disposalError, exception);
        }

        try
        {
            base.Dispose(disposing);
        }
        catch (Exception exception)
        {
            disposalError = CombineDisposalErrors(disposalError, exception);
        }

        if (disposalError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(disposalError).Throw();
    }

    public override async ValueTask DisposeAsync()
    {
        if (_managedDatabaseFactory is null)
        {
            await base.DisposeAsync().ConfigureAwait(false);
            return;
        }
        if (_disposed)
            return;

        Exception? disposalError = null;
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            disposalError = exception;
        }

        _disposed = true;
        try
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            disposalError = CombineDisposalErrors(disposalError, exception);
        }

        if (disposalError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(disposalError).Throw();
    }

    private static Exception CombineDisposalErrors(Exception? existing, Exception next)
        => existing is null
            ? next
            : new AggregateException("Multiple errors occurred while disposing the Ahtola connection.", existing, next);

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        if (RequiresAsyncExecution)
        {
            throw new PlatformNotSupportedException(
                "Synchronous transaction creation is not supported by the browser database source. "
                + "Use BeginTransactionAsync.");
        }
        ValidateCanBeginTransaction();

        return _transaction = new AhtolaTransaction(this, isolationLevel);
    }

    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCanBeginTransaction();
        return _transaction = await AhtolaTransaction
            .CreateAsync(this, isolationLevel, cancellationToken)
            .ConfigureAwait(false);
    }

    protected override DbCommand CreateDbCommand()
    {
        return new AhtolaCommand(this);
    }

    protected override DbBatch CreateDbBatch()
    {
        if (!CanCreateBatch)
            throw new NotSupportedException("Ahtola batch execution is not supported for embedded replica connections.");

        return new AhtolaBatch(this);
    }

    public int ExecuteNonQuery(string sql)
    {
        using var command = CreateCommand();
        command.CommandText = sql;

        return command.ExecuteNonQuery();
    }

    public void Sync()
    {
        SyncAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public AhtolaSyncResult Sync(AhtolaSyncOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SyncAsync(options, CancellationToken.None).GetAwaiter().GetResult();
    }

    public Task SyncAsync(CancellationToken cancellationToken = default)
    {
        _replicaOptions?.ThrowIfApplicationHttpReentrant(closing: false);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        if (State != ConnectionState.Open)
            throw new InvalidOperationException("Ahtola database is closed.");
        if (_managedReplicaHost is { } managedReplicaHost)
            return SyncManagedReplicaAsync(managedReplicaHost, new AhtolaSyncOptions(), cancellationToken);
        if (!Capabilities.SupportsSync)
            throw new NotSupportedException("Sync requires an embedded replica connection.");

        return (_replicaDatabase ?? throw new InvalidOperationException("Ahtola database is closed."))
            .SyncAsync(cancellationToken);
    }

    public Task<AhtolaSyncResult> SyncAsync(
        AhtolaSyncOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        _replicaOptions?.ThrowIfApplicationHttpReentrant(closing: false);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<AhtolaSyncResult>(cancellationToken);
        if (State != ConnectionState.Open)
            throw new InvalidOperationException("Ahtola database is closed.");
        if (_managedReplicaHost is { } managedReplicaHost)
            return SyncManagedReplicaAsync(managedReplicaHost, options, cancellationToken);
        if (!Capabilities.SupportsSync)
            throw new NotSupportedException("Sync requires an embedded replica connection.");

        return (_replicaDatabase ?? throw new InvalidOperationException("Ahtola database is closed."))
            .SyncAsync(options, cancellationToken);
    }

    /// <summary>
    /// Pulls and applies remote changes without pushing local changes (Turso's
    /// <c>TursoSyncDatabase.Pull</c>). Local changes that are still pending are preserved and
    /// pushed by a later <see cref="Push()"/> or <see cref="Sync()"/>.
    /// </summary>
    /// <returns>
    /// The outcome; <see cref="AhtolaSyncOutcome.RemoteChangesApplied"/> when remote changes were
    /// applied.
    /// </returns>
    public AhtolaSyncResult Pull()
        => PullAsync(new AhtolaSyncOptions(), CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc cref="Pull()"/>
    /// <param name="options">Per-call synchronization options.</param>
    public AhtolaSyncResult Pull(AhtolaSyncOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return PullAsync(options, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <inheritdoc cref="Pull()"/>
    /// <param name="cancellationToken">Cancels the pull.</param>
    public Task<AhtolaSyncResult> PullAsync(CancellationToken cancellationToken = default)
        => PullAsync(new AhtolaSyncOptions(), cancellationToken);

    /// <inheritdoc cref="Pull()"/>
    /// <param name="options">Per-call synchronization options.</param>
    /// <param name="cancellationToken">Cancels the pull.</param>
    public Task<AhtolaSyncResult> PullAsync(AhtolaSyncOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfCannotSynchronize();
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<AhtolaSyncResult>(cancellationToken);
        if (_managedReplicaHost is { } managedReplicaHost)
        {
            return RunManagedReplicaSyncOperationAsync(
                managedReplicaHost,
                (host, token) => host.PullAsync(options, token),
                cancellationToken);
        }

        return GetRegisteredReplicaDatabase().PullAsync(options, cancellationToken);
    }

    /// <summary>
    /// Pushes every local change that is pending when the call starts, without pulling remote
    /// changes (Turso's <c>TursoSyncDatabase.Push</c>). Batches stay bounded by
    /// <c>Push Operations Threshold</c>; several are sent when needed.
    /// </summary>
    /// <returns>
    /// A result whose <see cref="AhtolaSyncStatistics.CdcOperations"/> is the number of changes
    /// pushed. Its outcome is always <see cref="AhtolaSyncOutcome.UpToDate"/> because a push never
    /// applies remote changes.
    /// </returns>
    public AhtolaSyncResult Push()
        => PushAsync(new AhtolaSyncOptions(), CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc cref="Push()"/>
    /// <param name="options">Per-call synchronization options.</param>
    public AhtolaSyncResult Push(AhtolaSyncOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return PushAsync(options, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <inheritdoc cref="Push()"/>
    /// <param name="cancellationToken">Cancels the push.</param>
    public Task<AhtolaSyncResult> PushAsync(CancellationToken cancellationToken = default)
        => PushAsync(new AhtolaSyncOptions(), cancellationToken);

    /// <inheritdoc cref="Push()"/>
    /// <param name="options">Per-call synchronization options.</param>
    /// <param name="cancellationToken">Cancels the push.</param>
    public Task<AhtolaSyncResult> PushAsync(AhtolaSyncOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfCannotSynchronize();
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<AhtolaSyncResult>(cancellationToken);
        if (_managedReplicaHost is { } managedReplicaHost)
        {
            return RunManagedReplicaSyncOperationAsync(
                managedReplicaHost,
                (host, token) => host.PushAsync(options, token),
                cancellationToken);
        }

        return GetRegisteredReplicaDatabase().PushAsync(options, cancellationToken);
    }

    /// <summary>
    /// Checkpoints the embedded replica's local write-ahead log into its main database file
    /// (Turso's <c>TursoSyncDatabase.Checkpoint</c>). Unpushed local changes stay journaled and
    /// are pushed by the next push or sync. A pending checkpoint-recovery bundle, an unknown push
    /// outcome, an unresolved push conflict, or a partial replica that is still lazily loading
    /// pages makes the call fail closed; synchronize first.
    /// </summary>
    public void Checkpoint()
        => CheckpointAsync(CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc cref="Checkpoint()"/>
    /// <param name="cancellationToken">Cancels the checkpoint.</param>
    public Task CheckpointAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfCannotSynchronize();
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        if (_managedReplicaHost is { } managedReplicaHost)
        {
            return RunManagedReplicaSyncOperationAsync(
                managedReplicaHost,
                async (host, token) =>
                {
                    await host.CheckpointAsync(token).ConfigureAwait(false);
                    return true;
                },
                cancellationToken);
        }

        return GetRegisteredReplicaDatabase().CheckpointAsync(cancellationToken);
    }

    /// <summary>
    /// Returns a snapshot of the embedded replica's synchronization statistics (Turso's
    /// <c>TursoSyncDatabase.GetStats</c>): pending unpushed local changes, current main and revert
    /// WAL sizes, the synchronized server revision, and -- for the managed provider, tracked per
    /// replica file within this process -- the last successful pull and push times and the
    /// cumulative pull-updates traffic. Pure read: no network access and no local mutation.
    /// </summary>
    public AhtolaSyncStatistics GetSyncStatistics()
    {
        ThrowIfCannotSynchronize();
        return _managedReplicaHost is { } managedReplicaHost
            ? managedReplicaHost.GetSyncStatistics()
            : GetRegisteredReplicaDatabase().GetSyncStatisticsAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <inheritdoc cref="GetSyncStatistics()"/>
    /// <param name="cancellationToken">Cancels the read.</param>
    public Task<AhtolaSyncStatistics> GetSyncStatisticsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfCannotSynchronize();
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<AhtolaSyncStatistics>(cancellationToken);
        return _managedReplicaHost is { } managedReplicaHost
            ? Task.FromResult(managedReplicaHost.GetSyncStatistics())
            : GetRegisteredReplicaDatabase().GetSyncStatisticsAsync(cancellationToken);
    }

    private void ThrowIfCannotSynchronize()
    {
        _replicaOptions?.ThrowIfApplicationHttpReentrant(closing: false);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != ConnectionState.Open)
            throw new InvalidOperationException("Ahtola database is closed.");
        if (_managedReplicaHost is null && !Capabilities.SupportsSync)
            throw new NotSupportedException("Sync requires an embedded replica connection.");
    }

    private AhtolaReplicaDatabase GetRegisteredReplicaDatabase()
        => _replicaDatabase ?? throw new InvalidOperationException("Ahtola database is closed.");

    /// <summary>
    /// Returns an immutable classification of the managed embedded replica's open push conflict,
    /// or <see langword="null"/> when no conflict is recorded. Pure read: no network access and no
    /// local mutation, so it is safe to call at any time, including while synchronization is
    /// blocked by <see cref="AhtolaReplicaConflictPendingException"/>.
    /// </summary>
    /// <remarks>
    /// Turso's own sync engine treats a push conflict as terminal (see
    /// <c>turso-src/sync/engine/src/database_sync_operations.rs</c>, <c>wal_push</c>); this
    /// inspection and the matching
    /// <see cref="ResolveReplicaConflictAsync(AhtolaReplicaConflictResolution, AhtolaReplicaConflictResolutionOptions?, CancellationToken)"/>
    /// are an Ahtola managed extension over that behavior, not a port of it.
    /// </remarks>
    public Task<AhtolaReplicaConflictReport?> InspectReplicaConflictAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<AhtolaReplicaConflictReport?>(cancellationToken);
        if (State != ConnectionState.Open)
            throw new InvalidOperationException("Ahtola database is closed.");
        if (_managedReplicaHost is not { } host)
        {
            throw new NotSupportedException(
                "Replica conflict inspection requires a managed embedded replica connection.");
        }

        return host.InspectReplicaConflictAsync(cancellationToken);
    }

    /// <summary>
    /// Applies an explicit resolution to the managed embedded replica's open push conflict.
    /// Nothing is ever resolved automatically: until this succeeds and clears the conflict,
    /// explicit and automatic synchronization keep failing with
    /// <see cref="AhtolaReplicaConflictPendingException"/>.
    /// </summary>
    /// <param name="resolution">The resolution to apply.</param>
    /// <param name="options">
    /// Resolution policy. Required — with
    /// <see cref="AhtolaReplicaConflictResolutionOptions.AcknowledgeDataLoss"/> set — for
    /// <see cref="AhtolaReplicaConflictResolution.DiscardUnresolvedChanges"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    public Task<AhtolaReplicaConflictResolutionResult> ResolveReplicaConflictAsync(
        AhtolaReplicaConflictResolution resolution,
        AhtolaReplicaConflictResolutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        _replicaOptions?.ThrowIfApplicationHttpReentrant(closing: false);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<AhtolaReplicaConflictResolutionResult>(cancellationToken);
        if (State != ConnectionState.Open)
            throw new InvalidOperationException("Ahtola database is closed.");
        if (_managedReplicaHost is not { } host)
        {
            throw new NotSupportedException(
                "Replica conflict resolution requires a managed embedded replica connection.");
        }
        if (_transaction is not null)
        {
            throw new InvalidOperationException(
                "Managed embedded replica conflict resolution cannot run while a transaction is active.");
        }
        lock (_readerLock)
        {
            if (_openReaders.Count != 0)
            {
                throw new InvalidOperationException(
                    "Managed embedded replica conflict resolution cannot run while a data reader is active.");
            }
        }

        return ResolveManagedReplicaConflictAsync(host, resolution, options, cancellationToken);
    }

    private async Task<AhtolaReplicaConflictResolutionResult> ResolveManagedReplicaConflictAsync(
        ManagedReplicaConnectionHost host,
        AhtolaReplicaConflictResolution resolution,
        AhtolaReplicaConflictResolutionOptions? options,
        CancellationToken cancellationToken)
    {
        try
        {
            return await host.ResolveReplicaConflictAsync(resolution, options, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (host.TryGetDatabase(out var database))
                _managedDatabase = database;
        }
    }

    internal async Task QuiesceManagedReplicaAsync(
        Func<CancellationToken, Task> stagedOperation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stagedOperation);
        if (_managedReplicaHost is not { } host || State != ConnectionState.Open)
            throw new InvalidOperationException("Ahtola database is closed.");
        if (_transaction is not null)
            throw new InvalidOperationException("Managed embedded replica sync cannot run while a transaction is active.");
        lock (_readerLock)
        {
            if (_openReaders.Count != 0)
                throw new InvalidOperationException("Managed embedded replica sync cannot run while a data reader is active.");
        }

        await host.QuiesceAndReopenAsync(stagedOperation, cancellationToken).ConfigureAwait(false);
        _managedDatabase = host.Database;
    }

    private Task<AhtolaSyncResult> SyncManagedReplicaAsync(
        ManagedReplicaConnectionHost host,
        AhtolaSyncOptions options,
        CancellationToken cancellationToken)
        => RunManagedReplicaSyncOperationAsync(
            host,
            (replicaHost, token) => replicaHost.SyncAsync(options, token),
            cancellationToken);

    private async Task<T> RunManagedReplicaSyncOperationAsync<T>(
        ManagedReplicaConnectionHost host,
        Func<ManagedReplicaConnectionHost, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        if (_transaction is not null)
            throw new InvalidOperationException("Managed embedded replica sync cannot run while a transaction is active.");
        lock (_readerLock)
        {
            if (_openReaders.Count != 0)
                throw new InvalidOperationException("Managed embedded replica sync cannot run while a data reader is active.");
        }

        try
        {
            return await operation(host, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (host.TryGetDatabase(out var database))
                _managedDatabase = database;
        }
    }

    public override void ChangeDatabase(string databaseName)
    {
        throw new NotSupportedException("Ahtola does not support changing the active database.");
    }

    /// <summary>
    /// Returns the <c>MetaDataCollections</c> schema collection.
    /// </summary>
    public override DataTable GetSchema()
        => GetSchema(DbMetaDataCollectionNames.MetaDataCollections, null);

    /// <summary>
    /// Returns the requested schema collection.
    /// </summary>
    /// <param name="collectionName">The name of the collection to return.</param>
    public override DataTable GetSchema(string collectionName)
        => GetSchema(collectionName, null);

    /// <summary>
    /// Returns the requested schema collection, filtered by the supplied restrictions.
    /// </summary>
    /// <param name="collectionName">The name of the collection to return.</param>
    /// <param name="restrictionValues">The restriction values for the collection.</param>
    /// <remarks>
    /// The catalog is read with ordinary SQL on this connection, so remote Hrana and
    /// embedded-replica connections describe the database they are attached to instead of an
    /// empty local catalog. A statement the target rejects surfaces that engine's error.
    /// </remarks>
    public override DataTable GetSchema(string collectionName, string?[]? restrictionValues)
        => AhtolaSchemaCollections.GetSchema(this, collectionName, restrictionValues);

    internal int DefaultTimeout => _connectionOptions.DefaultTimeout;

    internal bool IsRemote => _remoteClient is not null;

    /// <summary>Binds <see cref="Guid"/> parameters as BLOBs (connection string Binary GUID).</summary>
    internal bool BinaryGuid => _connectionOptions.BinaryGuid;

    internal bool IsManagedReadOnly => _managedReadOnly;

    internal bool IsManaged => _managedReplicaHost is not null || _managedDatabase is not null;

    internal bool RequiresAsyncExecution => _managedDatabaseFactory is not null;

    /// <summary>
    /// Whether this connection's data source opted into serving provably
    /// read-only statements from a managed in-memory mirror.
    /// </summary>
    internal bool SupportsSynchronousReads
        => _managedDatabaseFactory?.SupportsSynchronousReads == true;

    /// <summary>
    /// Whether <paramref name="sql"/> may execute synchronously on this connection.
    /// </summary>
    internal bool AllowsSynchronousSql(string? sql)
        => !RequiresAsyncExecution
           || (SupportsSynchronousReads
               && AhtolaReadOnlySqlClassifier.IsProvenReadOnlyScript(sql));

    bool IBrowserSynchronousExecutionPolicy.SupportsSynchronousReads => SupportsSynchronousReads;

    bool IBrowserSynchronousExecutionPolicy.AllowsSynchronousSql(string? sql) => AllowsSynchronousSql(sql);

    /// <summary>
    /// Whether synchronous teardown can complete without owing durable work to the
    /// backing store. Any pending mutation fails closed and requires async cleanup.
    /// </summary>
    internal bool AllowsSynchronousTeardown
        => _managedDatabaseFactory is { SupportsSynchronousReads: true, HasPendingDurableWork: false };

    bool IAsyncExecutionConnection.RequiresAsyncExecution => RequiresAsyncExecution;

    internal AhtolaTransaction? Transaction => _transaction;

    internal bool ReadUncommitted
    {
        get => _readUncommitted;
        set
        {
            if (value && _managedSharedMemory)
                throw new NotSupportedException(ManagedSharedCacheContract.ReadUncommittedNotSupportedMessage);

            _readUncommitted = value;
        }
    }

    internal AhtolaNativeDatabase NativeDatabase
    {
        get
        {
            _replicaOptions?.ThrowIfApplicationHttpReentrant(closing: false);
            return _nativeDatabase ?? throw new InvalidOperationException("Ahtola database is closed.");
        }
    }

    internal IManagedConnectionAdapter ManagedConnection
        => _managedReplicaHost?.Database.Connection
           ?? _managedDatabase?.Connection
           ?? throw new InvalidOperationException("Ahtola database is closed.");

    IManagedConnectionAdapter? IManagedSchemaConnection.ManagedSchemaConnection
        => IsManaged ? ManagedConnection : null;

    internal IDisposable? EnterManagedReplicaOperation(CancellationToken cancellationToken)
    {
        if (_managedReplicaHost is not { } host)
            return null;

        // The transaction owns the path lease until it completes, so commands in that
        // transaction must be allowed to finish after a sync has begun waiting.
        if (_transaction is { IsCompleted: false } || host.HasSqlTransactionOperation)
            return null;

        return host.EnterLocalOperation(cancellationToken);
    }

    internal IDisposable? EnterManagedReplicaTransaction()
        => _managedReplicaHost?.EnterLocalOperation(CancellationToken.None);

    internal void ManagedReplicaStatementStarted(string sql)
        => _managedReplicaHost?.StatementStarted(sql);

    internal bool BeginManagedReplicaSqlTransaction(string sql, CancellationToken cancellationToken)
    {
        var keyword = SqlTransactionControl.GetFirstKeyword(sql);
        if ((keyword?.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) != true
             && keyword?.Equals("SAVEPOINT", StringComparison.OrdinalIgnoreCase) != true)
            || _managedReplicaHost is not { } host)
        {
            return false;
        }

        host.BeginSqlTransaction(cancellationToken);
        return true;
    }

    internal void ManagedReplicaStatementCompleted(string sql)
        => _managedReplicaHost?.StatementCompleted(sql);

    internal void ManagedReplicaStatementFailed()
        => _managedReplicaHost?.StatementFailed();

    internal void ManagedReplicaStatementClosed()
        => _managedReplicaHost?.StatementClosed();

    /// <summary>
    /// Returns committed local replica changes at a durable, exclusive watermark boundary.
    /// This is an internal hand-off to the following push implementation; it performs no network I/O.
    /// </summary>
    internal ReplicaLocalChangeBatch ReadManagedReplicaLocalChanges(int maximumChanges)
        => (_managedReplicaHost ?? throw new InvalidOperationException(
                "Local replica changes are available only for managed embedded replica connections."))
            .ReadLocalChanges(maximumChanges);

    /// <summary>
    /// Returns a read-only snapshot of this managed embedded replica connection's currently
    /// pending (not yet pushed) local changes, projected into Ahtola's public change-data-capture
    /// row contract (the same row shape as the real <c>turso_cdc</c> table). This performs no
    /// network I/O, never writes a real CDC table, and never advances the push acknowledgement
    /// watermark: calling it repeatedly, or interleaving it with an unrelated push, has no effect
    /// on either. See <see cref="AhtolaReplicaChangeRow"/> for the exact per-row guarantees and
    /// documented limitations (transaction grouping, delete pre-image requirements, and
    /// "after"-image reconstruction for rows superseded later in the same pending batch).
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The connection is not a managed embedded replica connection.
    /// </exception>
    /// <exception cref="AhtolaReplicaChangeCaptureException">
    /// Either a local transaction is currently open on this connection (peeking while a
    /// transaction is in progress could observe not-yet-committed writes, or writes the
    /// transaction later rolls back, and silently bake them into the projected row), or the
    /// pending batch contains an entry that cannot be safely represented in the
    /// change-data-capture row contract (a schema/DDL change, or a delete with no captured
    /// pre-image). Commit or roll back an open transaction and peek again.
    /// </exception>
    public AhtolaReplicaChangeCaptureBatch PeekPendingChangeCapture()
        => (_managedReplicaHost ?? throw new InvalidOperationException(
                "Pending change-data-capture is available only for managed embedded replica connections."))
            .PeekPendingChangeCapture();

    void ILocalReaderConnection.ReaderOpened(IConnectionOwnedReader reader)
    {
        lock (_readerLock)
            _openReaders.Add(reader);
    }

    void ILocalReaderConnection.ReaderClosed(IConnectionOwnedReader reader)
    {
        lock (_readerLock)
            _openReaders.Remove(reader);
    }

    internal void CommandOpened(AhtolaCommand command)
    {
        lock (_commandLock)
            _openCommands.Add(command);
    }

    internal void CommandClosed(AhtolaCommand command)
    {
        lock (_commandLock)
            _openCommands.Remove(command);
    }

    internal void ResetManagedReplicaCommandsForPublication() => ResetOpenCommands();

    /// <summary>
    /// Called by <see cref="ManagedReplicaConnectionHost"/> when a publication disposed this
    /// connection's managed database and could not reopen it. Drops the now-disposed adapter so
    /// <see cref="State"/> reports <see cref="ConnectionState.Closed"/> instead of advertising a
    /// connection whose every command would fail, and releases readers/commands bound to it.
    /// <see cref="Close"/> still tears the replica host down normally afterwards.
    /// </summary>
    internal void InvalidateManagedReplicaDatabase()
    {
        try
        {
            CloseOpenReaders();
        }
        finally
        {
            try
            {
                ResetOpenCommands();
            }
            finally
            {
                _managedDatabase = null;
            }
        }

    }

    /// <summary>
    /// Invoked after a publication reopened this connection's managed replica database, so a
    /// facade can re-register client callbacks (functions, aggregates, collations) on the new
    /// adapter. Runs inside the publication; it must not enter a replica operation.
    /// </summary>
    internal Action<IManagedConnectionAdapter>? ManagedReplicaDatabaseRestored { get; set; }

    /// <summary>
    /// The local managed connection of an open managed embedded replica, or null for any
    /// other mode (including a replica opened through a native sync companion).
    /// </summary>
    internal IManagedConnectionAdapter? ManagedReplicaConnection
        => _managedReplicaHost is not null ? _managedDatabase?.Connection : null;

    internal ManagedReplicaConnectionHost? ManagedReplicaHostForTesting => _managedReplicaHost;

    internal void RestoreManagedReplicaDatabase(IManagedDatabaseAdapter database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _managedDatabase = database;
        try
        {
            ApplyManagedReplicaFeatures(database.Connection);
            ApplyManagedConnectionOptions(database.Connection);
            ManagedReplicaDatabaseRestored?.Invoke(database.Connection);
        }
        catch
        {
            _managedDatabase = null;
            throw;
        }
    }

    internal void TransactionCompleted(AhtolaTransaction transaction)
    {
        if (ReferenceEquals(_transaction, transaction))
            _transaction = null;
    }

    internal void TransactionCompletedExternally(SqlTransactionCompletion completion)
    {
        if (completion == SqlTransactionCompletion.None)
            return;

        _remoteTransactionActive = false;
        _transaction?.MarkCompletedExternally();
        CloseRemoteSessionIfStateless();
    }

    internal void ValidateCommandCapabilities(string sql)
    {
        var keyword = SqlTransactionControl.GetFirstKeyword(sql);
        if (!Capabilities.SupportsAttach
            && (keyword?.Equals("ATTACH", StringComparison.OrdinalIgnoreCase) == true
                || keyword?.Equals("DETACH", StringComparison.OrdinalIgnoreCase) == true))
        {
            throw new NotSupportedException(
                "ATTACH and DETACH are supported only for local database connections.");
        }
    }

    internal async Task<RemoteStatementResult> ExecuteRemoteAsync(
        string sql,
        AhtolaParameterCollection parameters,
        bool wantRows,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        AhtolaRemoteClient.ValidateParameters(sql, parameters);
        for (var attempt = 0; ; attempt++)
        {
            var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
            var closeAfter = !_connectionOptions.ReadYourWrites && !_remoteTransactionActive;
            try
            {
                return await remoteClient.ExecuteAsync(sql, parameters, wantRows, commandTimeout, closeAfter, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AhtolaRemoteSqlException exception) when (exception.IsStreamExpired)
            {
                if (_remoteTransactionActive)
                {
                    RecordRemoteTransactionFailure(exception);
                    throw;
                }

                ResetRemoteSession();
                if (attempt != 0)
                    throw;
            }
            catch (AhtolaRemoteSqlException)
            {
                throw;
            }
            catch (AhtolaParameterException)
            {
                throw;
            }
            catch (Exception exception)
            {
                RecordRemoteTransactionFailure(exception);
                InvalidateRemoteSession();
                throw;
            }
        }
    }

    internal async Task<RemoteReaderExecution> ExecuteRemoteReaderAsync(
        string sql,
        AhtolaParameterCollection parameters,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        AhtolaRemoteClient.ValidateParameters(sql, parameters);
        var schemaSource = await CaptureRemoteReaderSchemaAsync(
                sql,
                commandTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        for (var attempt = 0; ; attempt++)
        {
            var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
            var closeAfter = !_connectionOptions.ReadYourWrites && !_remoteTransactionActive;
            try
            {
                var execution = await remoteClient.ExecuteCursorAsync(
                        sql,
                        parameters,
                        commandTimeout,
                        closeAfter,
                        cancellationToken,
                        exception =>
                        {
                            RecordRemoteTransactionFailure(exception);
                            if (exception is not AhtolaRemoteSqlException)
                                InvalidateRemoteSession();
                        })
                    .ConfigureAwait(false);
                return execution.WithSchemaSource(schemaSource);
            }
            catch (AhtolaRemoteSqlException exception) when (exception.IsStreamExpired)
            {
                if (_remoteTransactionActive)
                {
                    RecordRemoteTransactionFailure(exception);
                    throw;
                }

                ResetRemoteSession();
                if (attempt != 0)
                    throw;
            }
            catch (AhtolaRemoteSqlException)
            {
                throw;
            }
            catch (AhtolaParameterException)
            {
                throw;
            }
            catch (Exception exception)
            {
                RecordRemoteTransactionFailure(exception);
                InvalidateRemoteSession();
                throw;
            }
        }
    }

    private async Task<AhtolaSchemaCollections.ReaderSchemaSource?> CaptureRemoteReaderSchemaAsync(
        string sql,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        if (!AhtolaSchemaCollections.TryGetReaderSchemaTableName(sql, out var tableName))
            return null;

        try
        {
            var emptyParameters = new AhtolaParameterCollection();
            var tableInfo = await ExecuteRemoteSchemaStatementAsync(
                    $"PRAGMA table_info({AhtolaSchemaCollections.QuoteIdentifier(tableName)});",
                    emptyParameters,
                    commandTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            var columns = new List<AhtolaSchemaCollections.ReaderSchemaColumn>(tableInfo.Rows.Count);
            foreach (var row in tableInfo.Rows)
            {
                if (row.Count < 6)
                    return null;
                if (row[1].ToClrValue() is not string name)
                    return null;
                columns.Add(new AhtolaSchemaCollections.ReaderSchemaColumn(
                    name,
                    row[2].ToClrValue() as string ?? string.Empty,
                    row[3].GetInt64() == 0,
                    row[5].GetInt64() != 0,
                    IsUnique: false));
            }
            if (columns.Count == 0)
                return null;

            var indexList = await ExecuteRemoteSchemaStatementAsync(
                    $"PRAGMA index_list({AhtolaSchemaCollections.QuoteIdentifier(tableName)});",
                    emptyParameters,
                    commandTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            foreach (var indexRow in indexList.Rows)
            {
                if (indexRow.Count < 5
                    || indexRow[2].GetInt64() == 0
                    || indexRow[4].GetInt64() != 0)
                    continue;

                var indexName = indexRow[1].ToClrValue() as string;
                if (string.IsNullOrEmpty(indexName))
                    continue;
                var indexInfo = await ExecuteRemoteSchemaStatementAsync(
                        $"PRAGMA index_info({AhtolaSchemaCollections.QuoteIdentifier(indexName)});",
                        emptyParameters,
                        commandTimeout,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (indexInfo.Rows.Count != 1 || indexInfo.Rows[0].Count < 3)
                    continue;

                var indexedName = indexInfo.Rows[0][2].ToClrValue() as string;
                var position = columns.FindIndex(
                    column => column.Name.Equals(indexedName, StringComparison.OrdinalIgnoreCase));
                if (position >= 0)
                    columns[position] = columns[position] with { IsUnique = true };
            }

            return AhtolaSchemaCollections.CreateReaderSchemaSource(tableName, columns);
        }
        catch (AhtolaRemoteSqlException exception) when (exception.IsStreamExpired)
        {
            if (_remoteTransactionActive)
            {
                RecordRemoteTransactionFailure(exception);
                throw;
            }

            ResetRemoteSession();
            return null;
        }
        catch (AhtolaException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<RemoteStatementResult> ExecuteRemoteSchemaStatementAsync(
        string sql,
        AhtolaParameterCollection parameters,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
        var closeAfter = !_connectionOptions.ReadYourWrites && !_remoteTransactionActive;
        return await remoteClient
            .ExecuteAsync(
                sql,
                parameters,
                wantRows: true,
                commandTimeout,
                closeAfter,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<RemoteStatementResult>> ExecuteRemoteBatchAsync(
        IReadOnlyList<AhtolaBatchCommand> batchCommands,
        int commandTimeout,
        bool wantRows,
        CancellationToken cancellationToken)
    {
        AhtolaRemoteClient.ValidateParameters(batchCommands);
        for (var attempt = 0; ; attempt++)
        {
            var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
            var closeAfter = !_connectionOptions.ReadYourWrites && !_remoteTransactionActive;
            try
            {
                return await remoteClient.ExecuteBatchAsync(
                        batchCommands,
                        commandTimeout,
                        wantRows,
                        closeAfter,
                        cancellationToken,
                        step => TransactionCompletedExternally(
                            SqlTransactionControl.GetCompletion(batchCommands[step].CommandText)))
                    .ConfigureAwait(false);
            }
            catch (AhtolaRemoteSqlException exception) when (exception.IsStreamExpired)
            {
                if (_remoteTransactionActive)
                {
                    RecordRemoteTransactionFailure(exception);
                    throw;
                }

                ResetRemoteSession();
                if (attempt != 0)
                    throw;
            }
            catch (AhtolaRemoteSqlException)
            {
                throw;
            }
            catch (AhtolaParameterException)
            {
                throw;
            }
            catch (Exception exception)
            {
                RecordRemoteTransactionFailure(exception);
                InvalidateRemoteSession();
                throw;
            }
        }
    }

    internal void BeginRemoteTransaction(IsolationLevel isolationLevel)
    {
        var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
        if (_remoteTransactionActive)
            throw new InvalidOperationException("A transaction is already active on this connection.");

        _remoteTransactionActive = true;
        try
        {
            CloseOpenReaders();
            remoteClient
                .ExecuteAsync(GetRemoteBeginSql(isolationLevel), new AhtolaParameterCollection(), wantRows: false, DefaultTimeout, closeAfter: false, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }
        catch (AhtolaRemoteSqlException exception)
        {
            if (exception.IsStreamExpired)
                ResetRemoteSession();
            else
                _remoteTransactionActive = false;
            throw;
        }
        catch
        {
            InvalidateRemoteSession();
            throw;
        }
    }

    internal async Task BeginRemoteTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken)
    {
        var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
        if (_remoteTransactionActive)
            throw new InvalidOperationException("A transaction is already active on this connection.");

        _remoteTransactionActive = true;
        try
        {
            await CloseOpenReadersAsync().ConfigureAwait(false);
            await remoteClient
                .ExecuteAsync(
                    GetRemoteBeginSql(isolationLevel),
                    new AhtolaParameterCollection(),
                    wantRows: false,
                    DefaultTimeout,
                    closeAfter: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AhtolaRemoteSqlException exception)
        {
            if (exception.IsStreamExpired)
                ResetRemoteSession();
            else
                _remoteTransactionActive = false;
            throw;
        }
        catch
        {
            InvalidateRemoteSession();
            throw;
        }
    }

    internal void CommitRemoteTransaction()
    {
        var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
        if (!_remoteTransactionActive)
            throw new InvalidOperationException("No remote transaction is active on this connection.");

        try
        {
            CloseOpenReaders();
            remoteClient
                .ExecuteAsync("COMMIT", new AhtolaParameterCollection(), wantRows: false, DefaultTimeout, closeAfter: false, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }
        catch (AhtolaRemoteSqlException exception)
        {
            if (exception.IsStreamExpired)
                RecordRemoteTransactionFailure(exception);
            throw;
        }
        catch (Exception exception)
        {
            RecordRemoteTransactionFailure(exception);
            InvalidateRemoteSession();
            throw;
        }

        _remoteTransactionActive = false;
    }

    internal async Task CommitRemoteTransactionAsync(CancellationToken cancellationToken)
    {
        var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
        if (!_remoteTransactionActive)
            throw new InvalidOperationException("No remote transaction is active on this connection.");

        try
        {
            await CloseOpenReadersAsync().ConfigureAwait(false);
            await remoteClient
                .ExecuteAsync(
                    "COMMIT",
                    new AhtolaParameterCollection(),
                    wantRows: false,
                    DefaultTimeout,
                    closeAfter: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AhtolaRemoteSqlException exception)
        {
            if (exception.IsStreamExpired)
                RecordRemoteTransactionFailure(exception);
            throw;
        }
        catch (Exception exception)
        {
            RecordRemoteTransactionFailure(exception);
            InvalidateRemoteSession();
            throw;
        }

        _remoteTransactionActive = false;
    }

    internal void RollbackRemoteTransaction()
    {
        var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
        if (!_remoteTransactionActive)
            throw new InvalidOperationException("No remote transaction is active on this connection.");

        try
        {
            CloseOpenReaders();
            remoteClient
                .ExecuteAsync("ROLLBACK", new AhtolaParameterCollection(), wantRows: false, DefaultTimeout, closeAfter: false, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            _remoteTransactionActive = false;
        }
        catch (AhtolaRemoteSqlException exception)
        {
            if (exception.IsStreamExpired)
                RecordRemoteTransactionFailure(exception);
            throw;
        }
        catch (Exception exception)
        {
            RecordRemoteTransactionFailure(exception);
            InvalidateRemoteSession();
            throw;
        }
    }

    internal async Task RollbackRemoteTransactionAsync(CancellationToken cancellationToken)
    {
        var remoteClient = _remoteClient ?? throw new InvalidOperationException("Ahtola database is closed.");
        if (!_remoteTransactionActive)
            throw new InvalidOperationException("No remote transaction is active on this connection.");

        try
        {
            await CloseOpenReadersAsync().ConfigureAwait(false);
            await remoteClient
                .ExecuteAsync(
                    "ROLLBACK",
                    new AhtolaParameterCollection(),
                    wantRows: false,
                    DefaultTimeout,
                    closeAfter: false,
                    cancellationToken)
                .ConfigureAwait(false);
            _remoteTransactionActive = false;
        }
        catch (AhtolaRemoteSqlException exception)
        {
            if (exception.IsStreamExpired)
                RecordRemoteTransactionFailure(exception);
            throw;
        }
        catch (Exception exception)
        {
            RecordRemoteTransactionFailure(exception);
            InvalidateRemoteSession();
            throw;
        }
    }

    internal void CloseRemoteSessionIfStateless()
    {
        if (_connectionOptions.ReadYourWrites || _remoteClient is not { HasOpenSession: true } remoteClient)
            return;

        try
        {
            remoteClient.CloseAsync(DefaultTimeout, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            InvalidateRemoteSession();
        }
    }

    private void OpenRemote()
    {
        if (_connectionOptions.IsReplica)
        {
            OpenReplica(GetReplicaOptions());
            return;
        }

        ValidateDirectRemoteLocalProvider();
        if (_connectionOptions.HasAdvancedReplicaOptions)
            throw new NotSupportedException("Advanced sync options require an embedded replica connection.");
        var remoteEncryption = _connectionOptions.GetRemoteEncryptionOptions();
        if (_connectionOptions.IsWebSocketRemote)
        {
            // ws/wss selects the persistent Hrana WebSocket transport; every other remote
            // scheme keeps the stateless HTTP pipeline.
            _remoteClient = new AhtolaRemoteClient(
                _connectionOptions.GetRemoteWebSocketUri(),
                _connectionOptions.AuthToken,
                _connectionOptions.GetWebSocketOptions(),
                remoteEncryption,
                RemoteWebSocketConnectorFactory?.Invoke(),
                _authTokenProvider)
            {
                BinaryGuid = _connectionOptions.BinaryGuid,
            };
            return;
        }

        var endpoint = _connectionOptions.GetRemoteUri();
        var handler = RemoteMessageHandlerFactory?.Invoke();
        _remoteClient = handler is null
            ? new AhtolaRemoteClient(endpoint, _connectionOptions.AuthToken, remoteEncryption, _authTokenProvider)
            : new AhtolaRemoteClient(
                new HttpClient(handler, disposeHandler: false),
                endpoint,
                _connectionOptions.AuthToken,
                remoteEncryption,
                disposeHttpClient: true,
                authTokenProvider: _authTokenProvider);
        _remoteClient.BinaryGuid = _connectionOptions.BinaryGuid;
    }

    private async Task OpenRemoteReplicaAsync(
        AhtolaReplicaOptions options,
        CancellationToken cancellationToken)
    {
        if (!AhtolaReplicaProvider.HasRegisteredFactory)
        {
            await OpenManagedReplicaAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        var replicaDatabase = await AhtolaReplicaProvider
            .OpenRegisteredReplicaAsync(options, cancellationToken)
            .ConfigureAwait(false);
        SetReplicaDatabase(replicaDatabase);
    }

    private void OpenReplica(AhtolaReplicaOptions options)
    {
        if (AhtolaReplicaProvider.HasRegisteredFactory)
        {
            SetReplicaDatabase(AhtolaReplicaProvider.OpenRegisteredReplica(options));
            return;
        }

        OpenManagedReplica(options);
    }

    private void OpenManagedReplica(AhtolaReplicaOptions options)
    {
        var customTypes = AhtolaSyncExperimentalFeatures.ResolveManaged(options.ExperimentalFeatures);
        var replicaHost = ManagedReplicaConnectionHost.Open(options);
        try
        {
            SetManagedReplicaHost(replicaHost);
            _managedReplicaCustomTypes = customTypes;
            ApplyManagedReplicaFeatures(replicaHost.Database.Connection);
            ApplyManagedConnectionOptions();
            StartAutomaticManagedReplicaSync(replicaHost);
        }
        catch
        {
            _managedReplicaHost = null;
            _managedDatabase = null;
            replicaHost.Dispose();
            throw;
        }
    }

    private async Task OpenManagedReplicaAsync(AhtolaReplicaOptions options, CancellationToken cancellationToken)
    {
        var customTypes = AhtolaSyncExperimentalFeatures.ResolveManaged(options.ExperimentalFeatures);
        var replicaHost = await ManagedReplicaConnectionHost.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        try
        {
            SetManagedReplicaHost(replicaHost);
            _managedReplicaCustomTypes = customTypes;
            ApplyManagedReplicaFeatures(replicaHost.Database.Connection);
            await ApplyManagedConnectionOptionsAsync(cancellationToken).ConfigureAwait(false);
            StartAutomaticManagedReplicaSync(replicaHost);
        }
        catch
        {
            _managedReplicaHost = null;
            _managedDatabase = null;
            replicaHost.Dispose();
            throw;
        }
    }

    private void ValidateDirectRemoteLocalProvider()
    {
        if (_connectionOptions.LocalProvider == AhtolaLocalProvider.Managed)
        {
            throw new NotSupportedException(
                "Local Provider=Managed is supported only for local database and embedded replica connections.");
        }
    }

    private AhtolaReplicaOptions GetReplicaOptions()
    {
        if (_connectionOptions.GetEncryptionCipher().HasValue
            || !string.IsNullOrWhiteSpace(_connectionOptions["Encryption Key"]))
        {
            throw new InvalidOperationException(
                "Encryption Cipher and Encryption Key are local database options and cannot be used with remote Ahtola URLs. "
                + "Use Remote Encryption Cipher and Remote Encryption Key for embedded replicas.");
        }

        if (_replicaOptions is not null)
            return _replicaOptions;

        return _connectionOptions.CreateReplicaOptions(
            RemoteMessageHandlerFactory?.Invoke(),
            _authTokenProvider);
    }

    private void SetReplicaDatabase(AhtolaReplicaDatabase replicaDatabase)
    {
        if (_disposed)
        {
            replicaDatabase.Dispose();
            throw new ObjectDisposedException(nameof(AhtolaConnection));
        }

        _replicaDatabase = replicaDatabase;
        _nativeDatabase = replicaDatabase;
    }

    private void SetManagedReplicaHost(ManagedReplicaConnectionHost replicaHost)
    {
        if (_disposed)
        {
            replicaHost.Dispose();
            throw new ObjectDisposedException(nameof(AhtolaConnection));
        }

        _managedReplicaHost = replicaHost;
        _managedDatabase = replicaHost.Database;
        replicaHost.AttachConnection(this);
    }

    private void ValidateCanOpen()
    {
        _replicaOptions?.ThrowIfApplicationHttpReentrant(closing: false);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_nativeDatabase is not null || _managedReplicaHost is not null || _managedDatabase is not null || _remoteClient is not null)
            throw new InvalidOperationException("The connection is already open.");
        ValidateAutomaticSyncPolicy();
        ValidatePoolingOptions();
    }

    private void ValidateCanBeginTransaction()
    {
        _replicaOptions?.ThrowIfApplicationHttpReentrant(closing: false);
        if (_nativeDatabase is null && _managedReplicaHost is null && _managedDatabase is null && _remoteClient is null)
            throw new InvalidOperationException("Ahtola database is closed.");
        if (_transaction is not null)
            throw new InvalidOperationException("Parallel transactions are not supported.");
    }

    private void ValidatePoolingOptions()
    {
        if (!_connectionOptions.Pooling)
            return;

        var dataSource = _connectionOptions.DataSource;
        var mode = _connectionOptions.Mode;
        var eligibleManagedFile = Capabilities.SupportsPooling
            && !string.IsNullOrWhiteSpace(dataSource)
            && !dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            && !mode.Equals("Memory", StringComparison.OrdinalIgnoreCase);
        if (!eligibleManagedFile)
        {
            // Encrypted files are eligible: they are pooled under their cipher-and-key identity.
            throw new NotSupportedException(
                "Pooling=True is supported only for managed local file databases.");
        }
    }

    private void ValidateAutomaticSyncPolicy()
    {
        var syncInterval = _connectionOptions.SyncInterval;
        if (syncInterval < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(AhtolaConnectionStringBuilder.SyncInterval),
                syncInterval,
                "Sync Interval cannot be negative.");
        }

        if (syncInterval > 0
            && (!_connectionOptions.IsReplica
                || _connectionOptions.LocalProvider != AhtolaLocalProvider.Managed
                || AhtolaReplicaProvider.HasRegisteredFactory))
        {
            throw new NotSupportedException(
                "Sync Interval requires a managed embedded replica connection.");
        }
    }

    private void StartAutomaticManagedReplicaSync(ManagedReplicaConnectionHost replicaHost)
    {
        var syncInterval = _connectionOptions.SyncInterval;
        if (syncInterval <= 0 || !replicaHost.SupportsSync)
            return;

        var mode = _replicaOptions?.AutomaticSyncMode ?? _connectionOptions.AutomaticSyncMode;
        Func<CancellationToken, Task<AhtolaSyncResult>> operation = mode == AhtolaAutomaticSyncMode.PullOnly
            ? token => replicaHost.PullAsync(new AhtolaSyncOptions(), token)
            : token => replicaHost.SyncAsync(new AhtolaSyncOptions(), token);
        lock (_automaticSyncLock)
        {
            if (_automaticSyncCoordinator is not null)
                throw new InvalidOperationException("Automatic managed replica synchronization is already running.");

            var coordinator = new ManagedReplicaAutomaticSyncCoordinator(
                operation,
                TimeSpan.FromSeconds(syncInterval),
                Volatile.Read(ref _automaticSyncStatus),
                PublishAutomaticSyncStatus);
            Volatile.Write(ref _automaticSyncCoordinator, coordinator);
            coordinator.Start();
        }
    }

    private void PublishAutomaticSyncStatus(AhtolaAutomaticSyncStatus status)
    {
        Volatile.Write(ref _automaticSyncStatus, status);
        if (AutomaticSyncStatusChanged is null)
            return;

        _automaticSyncNotifications.Enqueue(status);
        if (Interlocked.Exchange(ref _automaticSyncNotificationDrainScheduled, 1) != 0)
            return;

        ThreadPool.UnsafeQueueUserWorkItem(
            static connection => connection.DrainAutomaticSyncNotifications(),
            this,
            preferLocal: false);
    }

    private void DrainAutomaticSyncNotifications()
    {
        try
        {
            while (_automaticSyncNotifications.TryDequeue(out var status))
            {
                var handlers = AutomaticSyncStatusChanged;
                if (handlers is null)
                    continue;

                var args = new AhtolaAutomaticSyncStatusChangedEventArgs(status);
                foreach (var callback in handlers.GetInvocationList())
                {
                    try
                    {
                        ((EventHandler<AhtolaAutomaticSyncStatusChangedEventArgs>)callback)(this, args);
                    }
                    catch
                    {
                        // Observers cannot stop synchronization.
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _automaticSyncNotificationDrainScheduled, 0);
            if (!_automaticSyncNotifications.IsEmpty
                && Interlocked.Exchange(ref _automaticSyncNotificationDrainScheduled, 1) == 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static connection => connection.DrainAutomaticSyncNotifications(),
                    this,
                    preferLocal: false);
            }
        }
    }

    internal static TimeSpan GetAutomaticSyncRetryDelay(int retryIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retryIndex);
        return TimeSpan.FromMilliseconds(50 * (1 << Math.Min(retryIndex, 2)));
    }

    internal static bool IsTransientAutomaticSyncFailure(Exception exception, CancellationToken cancellationToken)
    {
        // An unresolved push conflict — reported the first time as AhtolaReplicaConflictException
        // and on every subsequent attempt as AhtolaReplicaConflictPendingException — is never
        // retryable: retrying would re-push a batch the server already rejected. Automatic sync
        // stops and surfaces it so the application can resolve the conflict explicitly.
        if (exception is AhtolaReplicaConflictException or AhtolaReplicaConflictPendingException
            || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return AhtolaReplicaPushFailure.Classify(exception) == AhtolaReplicaPushFailureKind.TransientTransport;
    }

    private Exception? StopAutomaticManagedReplicaSync()
    {
        ManagedReplicaAutomaticSyncCoordinator? coordinator;
        lock (_automaticSyncLock)
            coordinator = Volatile.Read(ref _automaticSyncCoordinator);

        if (coordinator is null)
            return null;

        var failure = coordinator.Stop();
        lock (_automaticSyncLock)
            Volatile.Write(ref _automaticSyncCoordinator, null);

        // Keep the last success/failure details so a faulted loop stays diagnosable after Close.
        PublishAutomaticSyncStatus(coordinator.Status with
        {
            State = AhtolaAutomaticSyncState.Stopped,
            Attempt = 0,
            NextAttempt = null,
        });
        return failure;
    }

    private void OpenCore()
    {
        if (_connectionOptions.ForeignReadOnly
            && (_connectionOptions.IsRemote || _connectionOptions.LocalProvider != AhtolaLocalProvider.Managed))
        {
            throw new NotSupportedException(
                "Foreign Read Only requires Local Provider=Managed and a file-backed local Data Source.");
        }

        if (_connectionOptions.IsRemote)
        {
            OpenRemote();
            return;
        }

        ValidateLocalOnlyOptions();

        if (_connectionOptions.LocalProvider == AhtolaLocalProvider.Managed)
        {
            using var managedOptions = _connectionOptions.GetManagedLocalOpenOptions();
            OpenManagedDatabase(managedOptions);
            try
            {
                ApplyManagedConnectionOptions();
            }
            catch
            {
                Close();
                throw;
            }

            return;
        }

        var filename = _connectionOptions["Data Source"] ?? ":memory:";
        var cipher = _connectionOptions.GetEncryptionCipher();
        var hexkey = _connectionOptions["Encryption Key"];

        if (cipher.HasValue)
        {
            if (string.IsNullOrWhiteSpace(hexkey))
                throw new InvalidOperationException("Encryption Key is required when Encryption Cipher is specified.");

            _nativeDatabase = AhtolaNativeProvider.OpenDatabase(filename, cipher, hexkey);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(hexkey))
                throw new InvalidOperationException("Encryption Cipher is required when Encryption Key is specified.");

            _nativeDatabase = AhtolaNativeProvider.OpenDatabase(filename, cipher: null, encryptionKey: null);
        }
    }

    private void ValidateLocalOnlyOptions()
    {
        if (!string.IsNullOrWhiteSpace(_connectionOptions.AuthToken))
            throw new InvalidOperationException("Auth Token requires a remote Ahtola URL Data Source.");
        if (!string.IsNullOrWhiteSpace(_connectionOptions.ReplicaPath))
            throw new InvalidOperationException("Replica Path requires a remote Ahtola URL Data Source.");
        if (_connectionOptions.HasAdvancedReplicaOptions)
            throw new InvalidOperationException("Advanced sync options require a remote embedded replica connection.");
        if (_authTokenProvider is not null)
            throw new InvalidOperationException("AuthTokenProvider requires a remote Ahtola URL Data Source.");
        if (_connectionOptions.Tls.HasValue)
            throw new InvalidOperationException("Tls requires a remote Ahtola URL Data Source.");
    }

    private void OpenManagedDatabase(ManagedLocalOpenOptions options)
    {
        if (options.SharedMemoryName is not null)
        {
            _managedDatabase = ManagedSharedMemoryDatabase.Open(options.SharedMemoryName);
            _managedSharedMemory = true;
        }
        else if (_connectionOptions.Pooling
            && PageCodec is null
            && !options.ForeignReadOnly
            && !options.DataSource.Equals(":memory:", StringComparison.Ordinal))
        {
            // An encrypted database is pooled under its cipher-and-key identity, so only a
            // connection with the same key reuses it.
            var encryption = options.Encryption;
            var poolKey = ManagedConnectionPoolKey.Create(
                options.DataSource,
                options.ReadOnly,
                encryption?.CreatePoolIdentity());
            _managedPoolLease = ManagedConnectionPool.Rent(
                poolKey,
                () => encryption is null
                    ? new ManagedPooledDatabase(OpenUnencryptedManagedDatabase(poolKey.DataSource, options.ReadOnly))
                    : OpenEncryptedManagedDatabase(poolKey.DataSource, options.ReadOnly, encryption));
            _managedDatabase = _managedPoolLease.Database;
            _managedPoolKey = poolKey;
        }
        else if (options.Encryption is null && PageCodec is null && !options.ReadOnly)
        {
            var managedDatabase = ManagedDatabaseAdapter.Open(options.DataSource);
            managedDatabase.EnableDeferredCheckpoints();
            try
            {
                _ = managedDatabase.Connect();
                _managedDatabase = managedDatabase;
            }
            catch
            {
                managedDatabase.Dispose();
                throw;
            }
        }
        else
        {
            if (options.Encryption is not null && PageCodec is not null)
            {
                throw new InvalidOperationException(
                    "Built-in encryption cannot be combined with an external page codec.");
            }

            AhtolaEncryptionFileSystem? managedEncryptionFileSystem = null;
            AhtolaPageCodecFileSystem? managedPageCodecFileSystem = null;
            IManagedDatabaseAdapter? managedDatabase = null;
            try
            {
                IFileSystem fileSystem = PhysicalFileSystem.Instance;
                if (options.Encryption is not null)
                {
                    managedEncryptionFileSystem = new AhtolaEncryptionFileSystem(
                        PhysicalFileSystem.Instance,
                        options.Encryption);
                    fileSystem = managedEncryptionFileSystem;
                }
                else if (PageCodec is not null)
                {
                    managedPageCodecFileSystem = new AhtolaPageCodecFileSystem(
                        PhysicalFileSystem.Instance,
                        PageCodec);
                    fileSystem = managedPageCodecFileSystem;
                }

                var fileAdapter = ManagedDatabaseAdapter.OpenFile(
                    options.DataSource,
                    fileSystem,
                    readOnly: options.ReadOnly,
                    foreignReadOnly: options.ForeignReadOnly);
                fileAdapter.EnableDeferredCheckpoints();
                managedDatabase = fileAdapter;
                try
                {
                    _ = managedDatabase.Connect();
                    _managedDatabase = managedDatabase;
                    managedDatabase = null;
                    _managedEncryptionFileSystem = managedEncryptionFileSystem;
                    managedEncryptionFileSystem = null;
                    _managedPageCodecFileSystem = managedPageCodecFileSystem;
                    managedPageCodecFileSystem = null;
                }
                catch
                {
                    throw;
                }
            }
            finally
            {
                managedDatabase?.Dispose();
                managedEncryptionFileSystem?.Dispose();
                managedPageCodecFileSystem?.Dispose();
            }
        }

        if (!options.ReadOnly)
            return;

        try
        {
            using var command = CreateCommand();
            command.CommandText = "PRAGMA query_only = ON;";
            command.ExecuteNonQuery();
            _managedReadOnly = true;
        }
        catch
        {
            Close();
            throw;
        }
    }

    private void ApplyManagedConnectionOptions()
    {
        if (_connectionOptions.ForeignKeys.HasValue)
        {
            ExecuteNonQuery(
                "PRAGMA foreign_keys = "
                + (_connectionOptions.ForeignKeys.Value ? "1" : "0")
                + ";");
        }

        if (_connectionOptions.HasRecursiveTriggers)
        {
            ExecuteNonQuery(
                "PRAGMA recursive_triggers = "
                + (_connectionOptions.RecursiveTriggers ? "1" : "0")
                + ";");
        }
    }

    /// <summary>
    /// Applies the <c>Sync Experimental Features</c> the managed replica resolved at open. Runs
    /// again after a publication reopens the local database, which starts with defaults.
    /// </summary>
    private void ApplyManagedReplicaFeatures(IManagedConnectionAdapter connection)
    {
        if (_managedReplicaCustomTypes)
            connection.ExperimentalCustomTypesEnabled = true;
    }

    private void ApplyManagedConnectionOptions(IManagedConnectionAdapter connection)
    {
        if (_connectionOptions.ForeignKeys.HasValue)
        {
            ExecuteManagedNonQuery(
                connection,
                "PRAGMA foreign_keys = "
                + (_connectionOptions.ForeignKeys.Value ? "1" : "0")
                + ";");
        }

        if (_connectionOptions.HasRecursiveTriggers)
        {
            ExecuteManagedNonQuery(
                connection,
                "PRAGMA recursive_triggers = "
                + (_connectionOptions.RecursiveTriggers ? "1" : "0")
                + ";");
        }
    }

    private static void ExecuteManagedNonQuery(IManagedConnectionAdapter connection, string sql)
    {
        using var statement = connection.Prepare(sql);
        while (statement.Step() == StatementStepResult.Row)
        {
        }
    }

    private async Task ApplyManagedConnectionOptionsAsync(CancellationToken cancellationToken)
    {
        if (_connectionOptions.ForeignKeys.HasValue)
        {
            using var foreignKeys = CreateCommand();
            foreignKeys.CommandText =
                "PRAGMA foreign_keys = "
                + (_connectionOptions.ForeignKeys.Value ? "1" : "0")
                + ";";
            await foreignKeys.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_connectionOptions.HasRecursiveTriggers)
        {
            using var recursiveTriggers = CreateCommand();
            recursiveTriggers.CommandText =
                "PRAGMA recursive_triggers = "
                + (_connectionOptions.RecursiveTriggers ? "1" : "0")
                + ";";
            await recursiveTriggers.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens an encrypted database for the connection pool. The pooled entry owns the encryption
    /// file system, which copies the key, so it outlives the caller's encryption options.
    /// </summary>
    private static ManagedPooledDatabase OpenEncryptedManagedDatabase(
        string dataSource,
        bool readOnly,
        AhtolaEncryptionOptions encryption)
    {
        var fileSystem = new AhtolaEncryptionFileSystem(PhysicalFileSystem.Instance, encryption);
        IManagedDatabaseAdapter? managedDatabase = null;
        try
        {
            var adapter = ManagedDatabaseAdapter.OpenFile(dataSource, fileSystem, readOnly: readOnly);
            managedDatabase = adapter;
            adapter.EnableDeferredCheckpoints();
            _ = managedDatabase.Connect();
            return new ManagedPooledDatabase(managedDatabase, fileSystem);
        }
        catch
        {
            managedDatabase?.Dispose();
            fileSystem.Dispose();
            throw;
        }
    }

    private static IManagedDatabaseAdapter OpenUnencryptedManagedDatabase(string dataSource, bool readOnly)
    {
        var managedDatabase = readOnly
            ? ManagedDatabaseAdapter.OpenFile(dataSource, PhysicalFileSystem.Instance, readOnly: true)
            : ManagedDatabaseAdapter.Open(dataSource);
        // Turso's checkpoint policy: checkpoint once the WAL passes its threshold.
        managedDatabase.EnableDeferredCheckpoints();
        try
        {
            _ = managedDatabase.Connect();
            return managedDatabase;
        }
        catch
        {
            managedDatabase.Dispose();
            throw;
        }
    }

    private void CloseRemote()
    {
        var remoteClient = _remoteClient;
        if (remoteClient is null)
            return;

        Exception? closeError = null;
        try
        {
            CloseOpenReaders();
            ResetOpenCommands();
            if (_remoteTransactionActive)
            {
                remoteClient
                    .ExecuteAsync("ROLLBACK", new AhtolaParameterCollection(), wantRows: false, DefaultTimeout, closeAfter: true, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }
            else
            {
                remoteClient.CloseAsync(DefaultTimeout, CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            closeError = ex;
        }
        finally
        {
            remoteClient.Dispose();
            _remoteClient = null;
            _remoteTransactionActive = false;
            _readUncommitted = false;
            _managedReadOnly = false;
            _transaction?.Dispose();
        }

        if (closeError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(closeError).Throw();
    }

    private void InvalidateRemoteSession()
    {
        _remoteClient?.Dispose();
        _remoteClient = null;
        _remoteTransactionActive = false;
        _readUncommitted = false;
    }

    private void ResetRemoteSession()
    {
        _remoteClient?.ResetSession();
        _remoteTransactionActive = false;
        _readUncommitted = false;
    }

    private void RecordRemoteTransactionFailure(Exception exception)
    {
        if (_remoteTransactionActive)
            _transaction?.RecordFailure(exception);
        if (exception is AhtolaRemoteSqlException { IsStreamExpired: true })
            ResetRemoteSession();
    }

    private static string GetRemoteBeginSql(IsolationLevel isolationLevel)
        => isolationLevel == IsolationLevel.ReadUncommitted ? "BEGIN" : "BEGIN IMMEDIATE";

    private void CloseOpenReaders()
    {
        IConnectionOwnedReader[] readers;
        lock (_readerLock)
            readers = _openReaders.ToArray();
        foreach (var reader in readers)
            reader.CloseFromConnection();
    }

    private async ValueTask CloseOpenReadersAsync()
    {
        IConnectionOwnedReader[] readers;
        lock (_readerLock)
            readers = _openReaders.ToArray();
        List<Exception>? failures = null;
        foreach (var reader in readers)
        {
            try
            {
                await reader.CloseFromConnectionAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException("One or more readers could not be closed.", failures);
    }

    private void ResetOpenCommands()
    {
        AhtolaCommand[] commands;
        lock (_commandLock)
            commands = _openCommands.ToArray();
        foreach (var command in commands)
            command.ResetFromConnection();
    }
}
