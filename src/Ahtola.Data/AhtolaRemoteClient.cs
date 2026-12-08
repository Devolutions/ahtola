using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ahtola;

internal sealed partial class AhtolaRemoteClient : IDisposable
{
    /// <summary>
    /// HTTP header used to convey the remote encryption key alongside a push/pull request. Also
    /// used by <see cref="ManagedReplicaBootstrapper"/>'s raw HTTP bootstrap/pull requests so both
    /// paths speak the identical remote-encryption wire protocol.
    /// </summary>
    internal const string EncryptionKeyHeaderName = "x-turso-encryption-key";

    private readonly HttpClient? _httpClient;
    private readonly string? _authToken;
    private readonly Func<CancellationToken, ValueTask<string?>>? _authTokenProvider;
    private readonly string? _remoteEncryptionKey;
    private readonly bool _disposeHttpClient;
    private Uri _pipelineUri;
    private Uri _cursorUri;
    private readonly bool _allowV2Fallback;
    private RemoteProtocolVersion _protocolVersion;
    private readonly object _requestGate = new();
    private bool _requestInFlight;
    private string? _baton;
    private ulong? _replicationIndex;

    public AhtolaRemoteClient(
        Uri endpoint,
        string? authToken,
        AhtolaRemoteEncryptionOptions? remoteEncryption = null,
        Func<CancellationToken, ValueTask<string?>>? authTokenProvider = null)
        : this(
            AhtolaRemoteTransportSecurity.CreateRedirectSafeHttpClient(),
            endpoint,
            authToken,
            remoteEncryption,
            disposeHttpClient: true,
            automaticRedirectsDisabled: true,
            authTokenProvider)
    {
    }

    /// <param name="httpClient">The HTTP transport.</param>
    /// <param name="endpoint">The Hrana endpoint.</param>
    /// <param name="authToken">A static bearer token, used when no provider is configured.</param>
    /// <param name="remoteEncryption">Optional remote encryption configuration.</param>
    /// <param name="disposeHttpClient">Whether this client owns <paramref name="httpClient"/>.</param>
    /// <param name="automaticRedirectsDisabled">Whether the transport never follows redirects itself.</param>
    /// <param name="authTokenProvider">
    /// Optional bearer-token provider. When set it takes precedence over
    /// <paramref name="authToken"/> and is invoked once per HTTP request, so a rotated token is
    /// picked up by the next request without reopening the connection.
    /// </param>
    internal AhtolaRemoteClient(
        HttpClient httpClient,
        Uri endpoint,
        string? authToken,
        AhtolaRemoteEncryptionOptions? remoteEncryption = null,
        bool disposeHttpClient = false,
        bool automaticRedirectsDisabled = false,
        Func<CancellationToken, ValueTask<string?>>? authTokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(endpoint);

        _httpClient = httpClient;
        (_protocolVersion, _allowV2Fallback) = DetectProtocol(endpoint);
        _pipelineUri = CreateProtocolUri(
            endpoint,
            _protocolVersion == RemoteProtocolVersion.V2 ? "/v2/pipeline" : "/v3/pipeline");
        _cursorUri = CreateProtocolUri(endpoint, "/v3/cursor");
        _authToken = string.IsNullOrWhiteSpace(authToken) ? null : authToken;
        _authTokenProvider = authTokenProvider;
        _remoteEncryptionKey = remoteEncryption?.Base64Key;
        AhtolaRemoteTransportSecurity.Validate(
            _pipelineUri,
            CredentialValidationToken,
            remoteEncryptionConfigured: _remoteEncryptionKey is not null);
        AhtolaRemoteTransportSecurity.ValidateRedirectContract(
            automaticRedirectsDisabled,
            remoteEncryptionConfigured: _remoteEncryptionKey is not null);
        _disposeHttpClient = disposeHttpClient;
    }

    public bool HasOpenSession => _webSocketTransport?.HasOpenSession ?? _baton is not null;

    /// <summary>
    /// A non-null stand-in whenever a bearer credential is configured (statically or through a
    /// provider), used only for the up-front HTTPS and redirect-origin credential policy checks.
    /// </summary>
    private string? CredentialValidationToken
        => _authToken ?? (_authTokenProvider is null ? null : AuthTokenProviderPlaceholder);

    /// <summary>Stand-in credential used for transport policy checks when only a provider is set.</summary>
    internal const string AuthTokenProviderPlaceholder = "<auth-token-provider>";

    /// <summary>
    /// Resolves the bearer token for one request: the provider when configured (a blank result
    /// means "send no token"), otherwise the static token.
    /// </summary>
    internal static async ValueTask<string?> ResolveAuthTokenAsync(
        string? staticToken,
        Func<CancellationToken, ValueTask<string?>>? provider,
        CancellationToken cancellationToken)
    {
        if (provider is null)
            return string.IsNullOrWhiteSpace(staticToken) ? null : staticToken;

        var token = await provider(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    public void ResetSession()
    {
        _webSocketTransport?.ResetSession();
        _baton = null;
    }

    public async Task<RemoteStatementResult> ExecuteAsync(
        string sql,
        AhtolaParameterCollection parameters,
        bool wantRows,
        int commandTimeout,
        bool closeAfter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(parameters);

        ValidateParameters(sql, parameters);
        if (_webSocketTransport is { } webSocketTransport)
        {
            return await ExecuteOverWebSocketAsync(
                    webSocketTransport,
                    BuildStatement(sql, parameters, wantRows),
                    commandTimeout,
                    closeAfter,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var request = new RemotePipelineRequest
        {
            Baton = _baton,
            Requests =
            [
                RemoteStreamRequest.Execute(BuildStatement(sql, parameters, wantRows)),
            ],
        };

        if (closeAfter)
            request.Requests.Add(RemoteStreamRequest.Close());

        var response = await SendPipelineAsync(request, commandTimeout, cancellationToken).ConfigureAwait(false);
        UpdateSession(response, closeAfter);
        return ExtractExecuteResult(response);
    }

    public async Task<RemoteReaderExecution> ExecuteCursorAsync(
        string sql,
        AhtolaParameterCollection parameters,
        int commandTimeout,
        bool closeAfter,
        CancellationToken cancellationToken,
        Action<Exception>? failureCallback = null)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(parameters);

        ValidateParameters(sql, parameters);
        if (_webSocketTransport is { } webSocketTransport)
        {
            return await ExecuteCursorOverWebSocketAsync(
                    webSocketTransport,
                    sql,
                    parameters,
                    commandTimeout,
                    closeAfter,
                    cancellationToken,
                    failureCallback)
                .ConfigureAwait(false);
        }

        if (_protocolVersion == RemoteProtocolVersion.V2)
        {
            var buffered = await ExecuteAsync(
                    sql,
                    parameters,
                    wantRows: true,
                    commandTimeout,
                    closeAfter,
                    cancellationToken)
                .ConfigureAwait(false);
            return RemoteReaderExecution.FromBuffered(buffered);
        }

        var request = new RemoteCursorRequest
        {
            Baton = _baton,
            Batch = new RemoteBatch
            {
                Steps =
                [
                    new RemoteBatchStep
                    {
                        Statement = BuildStatement(sql, parameters, wantRows: true),
                    },
                ],
                ReplicationIndex = _replicationIndex?.ToString(CultureInfo.InvariantCulture),
            },
        };

        var cursor = await SendCursorAsync(
                request,
                commandTimeout,
                closeAfter,
                cancellationToken,
                failureCallback)
            .ConfigureAwait(false);
        return cursor is null
            ? RemoteReaderExecution.FromBuffered(
                await ExecuteAsync(
                        sql,
                        parameters,
                        wantRows: true,
                        commandTimeout,
                        closeAfter,
                        cancellationToken)
                    .ConfigureAwait(false))
            : RemoteReaderExecution.FromCursor(cursor);
    }

    public async Task<IReadOnlyList<RemoteStatementResult>> ExecuteBatchAsync(
        IReadOnlyList<AhtolaBatchCommand> commands,
        int commandTimeout,
        bool wantRows,
        bool closeAfter,
        CancellationToken cancellationToken,
        Action<int>? stepSucceeded = null)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (commands.Count == 0)
            throw new InvalidOperationException("Batch must contain at least one command.");
        ValidateParameters(commands);

        var steps = new List<RemoteBatchStep>(commands.Count);
        foreach (var command in commands)
        {
            steps.Add(new RemoteBatchStep
            {
                Condition = command.RemoteCondition is null ? null : BuildCondition(command.RemoteCondition),
                Statement = BuildStatement(command.CommandText, command.Parameters, wantRows),
            });
        }

        var batch = new RemoteBatch
        {
            Steps = steps,
            ReplicationIndex = _replicationIndex?.ToString(CultureInfo.InvariantCulture),
        };

        if (_webSocketTransport is { } webSocketTransport)
        {
            var batchResult = await ExecuteBatchOverWebSocketAsync(
                    webSocketTransport,
                    batch,
                    commandTimeout,
                    closeAfter,
                    cancellationToken)
                .ConfigureAwait(false);
            return ProcessBatchResult(
                batchResult,
                commands.Count,
                stepSucceeded,
                replicaPush: false,
                replayedChangeContexts: null);
        }

        var request = new RemotePipelineRequest
        {
            Baton = _baton,
            Requests =
            [
                RemoteStreamRequest.Batch(batch),
            ],
        };

        if (closeAfter)
            request.Requests.Add(RemoteStreamRequest.Close());

        var response = await SendPipelineAsync(request, commandTimeout, cancellationToken).ConfigureAwait(false);
        UpdateSession(response, closeAfter);
        return ExtractBatchResults(response, commands.Count, stepSucceeded);
    }
    /// <summary>
    /// Replays a durably captured managed-replica batch using the same guarded Hrana batch
    /// shape as Turso v0.7.2's <c>send_push_batch</c>. A caller acknowledges its local journal
    /// only after this method returns successfully.
    /// </summary>
    internal async Task PushReplicaChangesAsync(
        ReplicaLocalChangeBatch changes,
        string clientId,
        long sourcePullGeneration,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        if (changes.Changes.Count == 0)
            return;

        var guarded = new RemoteBatchCondition
        {
            Type = "not",
            Condition = new RemoteBatchCondition { Type = "is_autocommit" },
        };
        var steps = new List<RemoteBatchStep>(checked(changes.Changes.Count + 4))
        {
            new()
            {
                Statement = BuildStatement("BEGIN IMMEDIATE", new AhtolaParameterCollection(), wantRows: false),
            },
            new()
            {
                Condition = guarded,
                Statement = BuildStatement(
                    "CREATE TABLE IF NOT EXISTS turso_sync_last_change_id (client_id TEXT PRIMARY KEY, pull_gen INTEGER, change_id INTEGER)",
                    new AhtolaParameterCollection(),
                    wantRows: false),
            },
        };

        var replayedChangeSteps = new List<int>(changes.Changes.Count);
        var replayedChangeContexts = new Dictionary<int, ReplicaPushConflictContext>();
        var replayedStatements = new HashSet<long>();
        foreach (var change in changes.Changes)
        {
            // A multi-row statement is represented by more than one update hook record. Only its
            // first record carries SQL; the rest name that record through StatementSequence and
            // are transmitted by replaying it once.
            if (!change.CarriesStatementSql)
                continue;

            replayedStatements.Add(change.Sequence);
            var step = steps.Count;
            replayedChangeSteps.Add(step);
            replayedChangeContexts.Add(
                step,
                new ReplicaPushConflictContext(
                    change.Kind == ReplicaLocalChangeKind.Schema
                        ? AhtolaReplicaConflictKind.SchemaChange
                        : AhtolaReplicaConflictKind.RowWrite,
                    change.Sequence));
            steps.Add(new RemoteBatchStep
            {
                Condition = guarded,
                Statement = BuildStatement(change.Sql, new AhtolaParameterCollection(), wantRows: false),
            });
        }

        if (replayedChangeSteps.Count == 0)
            throw new InvalidDataException("Managed replica journal batch has no replayable SQL.");

        // The batch watermark retires every sequence in the batch, so every sequence in it has to
        // be covered by a statement that was, or is being, transmitted.
        ValidateReplicaPushCoverage(changes, replayedStatements);

        var watermarkStep = steps.Count;
        var watermarkParameters = new AhtolaParameterCollection();
        watermarkParameters.Add(clientId);
        watermarkParameters.Add(sourcePullGeneration);
        watermarkParameters.Add(changes.Changes[^1].Sequence);
        var watermarkStatement = BuildStatement(
            "INSERT INTO turso_sync_last_change_id(client_id, pull_gen, change_id) VALUES (?, ?, ?) ON CONFLICT(client_id) DO UPDATE SET pull_gen=excluded.pull_gen, change_id=excluded.change_id",
            watermarkParameters,
            wantRows: false);
        steps.Add(new RemoteBatchStep { Condition = guarded, Statement = watermarkStatement });

        var commitStep = steps.Count;
        steps.Add(new RemoteBatchStep
        {
            Statement = BuildStatement("COMMIT", new AhtolaParameterCollection(), wantRows: false),
        });

        var succeeded = new bool[steps.Count];
        if (_webSocketTransport is { } webSocketTransport)
        {
            var webSocketBatch = await ExecuteBatchOverWebSocketAsync(
                    webSocketTransport,
                    new RemoteBatch { Steps = steps },
                    commandTimeout,
                    closeAfter: false,
                    cancellationToken)
                .ConfigureAwait(false);
            _ = ProcessBatchResult(
                webSocketBatch,
                steps.Count,
                step => succeeded[step] = true,
                replicaPush: true,
                replayedChangeContexts);
        }
        else
        {
            var request = new RemotePipelineRequest
            {
                Requests = [RemoteStreamRequest.Batch(new RemoteBatch { Steps = steps })],
            };
            var response = await SendPipelineAsync(request, commandTimeout, cancellationToken, replicaPush: true).ConfigureAwait(false);
            UpdateSession(response, closeAfter: false);

            _ = ExtractBatchResults(
                response,
                steps.Count,
                step => succeeded[step] = true,
                replicaPush: true,
                replayedChangeContexts: replayedChangeContexts);
        }

        foreach (var step in replayedChangeSteps)
        {
            if (!succeeded[step])
                throw new AhtolaException("Remote replica push skipped a local change.", AhtolaReplicaPushFailureKind.InvalidLocalState);
        }
        if (!succeeded[watermarkStep] || !succeeded[commitStep])
            throw new AhtolaException("Remote replica push did not commit its acknowledgement watermark.", AhtolaReplicaPushFailureKind.InvalidLocalState);
    }

    /// <summary>
    /// Proves that acknowledging <paramref name="changes"/> can only retire rows a push transmits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A row whose journal entry names no statement at all, or names one inside this batch that is
    /// not being replayed, was never sent and must not be acknowledged.
    /// </para>
    /// <para>
    /// A statement below the batch's first sequence belongs to an earlier batch that already
    /// transmitted it. The journal is the authority on whether that batch was acknowledged rather
    /// than discarded — it proves exactly that in
    /// <c>ManagedReplicaChangeJournal.ValidateBatchIsFullyReplayable</c> before this request is
    /// built — so this check must accept it. Re-deriving a stricter rule here would reject a batch
    /// the journal certified and wedge synchronization permanently for any replica whose watermark
    /// once split a statement.
    /// </para>
    /// </remarks>
    private static void ValidateReplicaPushCoverage(
        ReplicaLocalChangeBatch changes,
        HashSet<long> replayedStatements)
    {
        foreach (var change in changes.Changes)
        {
            if (change.CarriesStatementSql)
                continue;

            var coveredHere = replayedStatements.Contains(change.StatementSequence);
            var coveredEarlier = change.StatementSequence > 0
                                 && change.StatementSequence < changes.FirstSequence;
            if (!coveredHere && !coveredEarlier)
            {
                throw new InvalidDataException(
                    $"Managed replica journal entry {change.Sequence} is not covered by any statement in "
                    + "this push batch, so acknowledging the batch would retire a change the remote "
                    + "never received.");
            }
        }
    }

    /// <summary>Runs the push coverage rule against a batch, without any network access.</summary>
    internal static void ValidateReplicaPushCoverageForTesting(ReplicaLocalChangeBatch changes)
    {
        var replayed = new HashSet<long>();
        foreach (var change in changes.Changes)
        {
            if (change.CarriesStatementSql)
                replayed.Add(change.Sequence);
        }

        ValidateReplicaPushCoverage(changes, replayed);
    }

    internal async Task<(long PullGeneration, long ChangeId)?> ReadReplicaPushWatermarkAsync(
        string clientId,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var parameters = new AhtolaParameterCollection();
        parameters.Add(clientId);

        RemoteStatementResult result;
        try
        {
            result = await ExecuteAsync(
                    "SELECT pull_gen, change_id FROM turso_sync_last_change_id WHERE client_id = ?",
                    parameters,
                    wantRows: true,
                    commandTimeout,
                    closeAfter: true,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AhtolaRemoteSqlException exception) when (
            exception.RemoteErrorMessage?.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true)
        {
            return null;
        }

        if (result.Rows.Count == 0)
            return null;
        if (result.Rows.Count != 1 || result.Rows[0].Count != 2)
        {
            throw new AhtolaException(
                "Remote replica push acknowledgement returned an invalid result shape.",
                AhtolaReplicaPushFailureKind.InvalidLocalState);
        }

        var pullGeneration = result.Rows[0][0].GetInt64();
        var changeId = result.Rows[0][1].GetInt64();
        if (pullGeneration < 0 || changeId < 0)
        {
            throw new AhtolaException(
                "Remote replica push acknowledgement returned an invalid watermark.",
                AhtolaReplicaPushFailureKind.InvalidLocalState);
        }
        return (pullGeneration, changeId);
    }

    public async Task CloseAsync(int commandTimeout, CancellationToken cancellationToken)
    {
        if (_webSocketTransport is { } webSocketTransport)
        {
            await CloseOverWebSocketAsync(webSocketTransport, commandTimeout, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_baton is null)
            return;

        var request = new RemotePipelineRequest
        {
            Baton = _baton,
            Requests = [RemoteStreamRequest.Close()],
        };

        var response = await SendPipelineAsync(request, commandTimeout, cancellationToken).ConfigureAwait(false);
        UpdateSession(response, closeAfter: false);
        ValidateCloseResult(response);
        _baton = null;
    }

    public void Dispose()
    {
        _webSocketTransport?.Dispose();
        if (_disposeHttpClient)
            _httpClient?.Dispose();
    }

    private async Task<RemotePipelineResponse> SendPipelineAsync(
        RemotePipelineRequest request,
        int commandTimeout,
        CancellationToken cancellationToken,
        bool replicaPush = false,
        bool requestLeaseHeld = false)
    {
        if (!requestLeaseHeld)
            EnterRequest();
        try
        {
            using var timeout = CreateTimeout(commandTimeout, cancellationToken);
            var effectiveCancellationToken = timeout?.Token ?? cancellationToken;

            var json = JsonSerializer.Serialize(
                request,
                AhtolaRemoteJsonContext.Default.RemotePipelineRequest);
            using var response = await SendProtocolRequestAsync(
                    _pipelineUri,
                    json,
                    effectiveCancellationToken)
                .ConfigureAwait(false);
            var body = await ReadResponseBodyAsync(response, effectiveCancellationToken).ConfigureAwait(false);
            if (ShouldFallbackToV2(response, request.Baton))
            {
                _protocolVersion = RemoteProtocolVersion.V2;
                _pipelineUri = CreateProtocolUri(_pipelineUri, "/v2/pipeline");
                using var fallbackResponse = await SendProtocolRequestAsync(
                        _pipelineUri,
                        json,
                        effectiveCancellationToken)
                    .ConfigureAwait(false);
                var fallbackBody = await ReadResponseBodyAsync(fallbackResponse, effectiveCancellationToken).ConfigureAwait(false);
                return ParsePipelineResponse(fallbackResponse, fallbackBody, replicaPush);
            }

            if (_protocolVersion == RemoteProtocolVersion.Unknown)
                _protocolVersion = RemoteProtocolVersion.V3;
            return ParsePipelineResponse(response, body, replicaPush);
        }
        finally
        {
            if (!requestLeaseHeld)
                ExitRequest();
        }
    }

    private async Task<RemoteCursor?> SendCursorAsync(
        RemoteCursorRequest request,
        int commandTimeout,
        bool closeAfter,
        CancellationToken cancellationToken,
        Action<Exception>? failureCallback)
    {
        EnterRequest();
        var cursorOwnsRequest = false;
        using var timeout = CreateTimeout(commandTimeout, cancellationToken);
        var effectiveCancellationToken = timeout?.Token ?? cancellationToken;
        var json = JsonSerializer.Serialize(
            request,
            AhtolaRemoteJsonContext.Default.RemoteCursorRequest);

        HttpResponseMessage? response = null;
        try
        {
            response = await SendProtocolRequestAsync(
                    _cursorUri,
                    json,
                    effectiveCancellationToken)
                .ConfigureAwait(false);
            if (ShouldFallbackToV2(response, request.Baton))
            {
                response.Dispose();
                response = null;
                _protocolVersion = RemoteProtocolVersion.V2;
                _pipelineUri = CreateProtocolUri(_pipelineUri, "/v2/pipeline");
                return null;
            }

            if (_protocolVersion == RemoteProtocolVersion.Unknown)
                _protocolVersion = RemoteProtocolVersion.V3;
            if (!response.IsSuccessStatusCode)
            {
                var body = await ReadResponseBodyAsync(response, effectiveCancellationToken).ConfigureAwait(false);
                throw CreateHttpException(response, body, replicaPush: false);
            }

            var stream = await response.Content.ReadAsStreamAsync(effectiveCancellationToken).ConfigureAwait(false);
            var cursor = new RemoteHttpCursor(
                this,
                response,
                stream,
                commandTimeout,
                closeAfter,
                failureCallback);
            cursorOwnsRequest = true;
            response = null;
            try
            {
                await cursor.InitializeAsync(effectiveCancellationToken).ConfigureAwait(false);
                return cursor;
            }
            catch
            {
                await cursor.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            response?.Dispose();
            throw;
        }
        finally
        {
            if (!cursorOwnsRequest)
                ExitRequest();
        }
    }

    private async Task<HttpResponseMessage> SendProtocolRequestAsync(
        Uri requestUri,
        string json,
        CancellationToken cancellationToken)
    {
        var httpClient = _httpClient ?? throw new InvalidOperationException(
            "This remote client uses the Hrana WebSocket transport and has no HTTP pipeline.");
        var authToken = await ResolveAuthTokenAsync(_authToken, _authTokenProvider, cancellationToken)
            .ConfigureAwait(false);
        return await AhtolaRemoteTransportSecurity
            .SendAsync(
                httpClient,
                requestUri,
                uri => CreateProtocolHttpRequest(uri, json, authToken),
                authToken ?? CredentialValidationToken,
                remoteEncryptionConfigured: _remoteEncryptionKey is not null,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string> ReadResponseBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
        => await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

    private RemotePipelineResponse ParsePipelineResponse(
        HttpResponseMessage response,
        string body,
        bool replicaPush)
    {
        if (!response.IsSuccessStatusCode)
            throw CreateHttpException(response, body, replicaPush);

        try
        {
            return JsonSerializer.Deserialize(
                       body,
                       AhtolaRemoteJsonContext.Default.RemotePipelineResponse)
                   ?? throw new AhtolaException("Remote request returned an empty response.");
        }
        catch (JsonException ex)
        {
            throw new AhtolaException($"Unable to parse remote response: {ex.Message}");
        }
    }

    private static AhtolaException CreateHttpException(
        HttpResponseMessage response,
        string body,
        bool replicaPush)
    {
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return new AhtolaReplicaConflictException(
                $"Remote replica push conflicted with HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {body}");
        }

        return new AhtolaException(
            $"Remote request failed with HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {body}",
            response.StatusCode,
            replicaPush);
    }

    private bool ShouldFallbackToV2(HttpResponseMessage response, string? requestBaton)
        => _protocolVersion == RemoteProtocolVersion.Unknown
           && _allowV2Fallback
           && requestBaton is null
           && response.StatusCode == HttpStatusCode.NotFound;

    private static CancellationTokenSource? CreateTimeout(int commandTimeout, CancellationToken cancellationToken)
    {
        if (commandTimeout <= 0 && !cancellationToken.CanBeCanceled)
            return null;

        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (commandTimeout > 0)
            timeout.CancelAfter(TimeSpan.FromSeconds(commandTimeout));
        return timeout;
    }

    private HttpRequestMessage CreateProtocolHttpRequest(Uri requestUri, string json, string? authToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        if (authToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
        if (_remoteEncryptionKey is not null)
            request.Headers.TryAddWithoutValidation(EncryptionKeyHeaderName, _remoteEncryptionKey);
        return request;
    }

    /// <summary>
    /// Deserializes a Hrana result payload through source-generated metadata only, so the
    /// remote path stays NativeAOT- and trim-safe (no reflection-based fallback).
    /// </summary>
    internal static T DeserializeRemoteResult<T>(JsonElement result, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return result.Deserialize(typeInfo)
                   ?? throw new AhtolaException("Remote response returned an empty result.");
        }
        catch (JsonException ex)
        {
            throw new AhtolaException($"Unable to parse remote response: {ex.Message}");
        }
    }

    internal static JsonTypeInfo<RemoteStatementResult> StatementResultTypeInfo
        => AhtolaRemoteJsonContext.Default.RemoteStatementResult;

    internal static JsonTypeInfo<RemoteBatchResult> BatchResultTypeInfo
        => AhtolaRemoteJsonContext.Default.RemoteBatchResult;

    /// <summary>Binds <see cref="Guid"/> parameters as BLOBs (the connection's Binary GUID option).</summary>
    internal bool BinaryGuid { get; set; }

    private RemoteStatement BuildStatement(string sql, AhtolaParameterCollection parameters, bool wantRows)
    {
        var bindings = AhtolaParameterBindings.Create(sql, parameters);
        var statement = new RemoteStatement
        {
            Sql = sql,
            WantRows = wantRows,
        };

        for (var index = 1; index <= bindings.Map.Count; index++)
        {
            if (!bindings.Map.IsReferenced(index))
                continue;

            var parameter = bindings.GetParameter(index);
            var value = RemoteRequestValue.FromAhtolaValue(parameter.ToValue(BinaryGuid));
            var sqlName = bindings.Map.GetName(index);
            if (sqlName is null)
            {
                statement.Args.Add(value);
            }
            else
            {
                statement.NamedArgs.Add(new RemoteNamedArg
                {
                    Name = sqlName,
                    Value = value,
                });
            }
        }

        return statement;
    }

    internal static void ValidateParameters(string sql, AhtolaParameterCollection parameters)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(parameters);
        var bindings = AhtolaParameterBindings.Create(sql, parameters);
        for (var index = 1; index <= bindings.Map.Count; index++)
        {
            if (!bindings.Map.IsReferenced(index))
                continue;

            var value = bindings.GetParameter(index).ToValue();
            if (value.ValueType == AhtolaValueType.Real && !double.IsFinite(value.RealValue))
            {
                throw new AhtolaParameterException(
                    "Only finite numbers (not Infinity or NaN) can be passed as remote arguments.");
            }
        }
    }

    internal static void ValidateParameters(IReadOnlyList<AhtolaBatchCommand> commands)
    {
        foreach (var command in commands)
            ValidateParameters(command.CommandText, command.Parameters);
    }

    private static RemoteBatchCondition BuildCondition(AhtolaRemoteBatchCondition condition)
    {
        var remote = new RemoteBatchCondition
        {
            Type = condition.Type,
            Step = condition.Step,
            Condition = condition.Operand is null ? null : BuildCondition(condition.Operand),
        };
        if (condition.Operands is not null)
        {
            remote.Conditions = new List<RemoteBatchCondition>(condition.Operands.Count);
            foreach (var operand in condition.Operands)
                remote.Conditions.Add(BuildCondition(operand));
        }

        return remote;
    }

    private static RemoteStatementResult ExtractExecuteResult(RemotePipelineResponse response)
    {
        if (response.Results.Count == 0)
            throw new AhtolaException("Remote request returned no results.");

        var result = response.Results[0];
        RemoteStatementResult statementResult;
        switch (result.Type)
        {
            case "ok":
                if (result.Response is null)
                    throw new AhtolaException("Remote request returned an empty ok response.");
                if (result.Response.Type != "execute")
                    throw new AhtolaException($"Remote request returned unexpected response type: {result.Response.Type}");
                statementResult = result.Response.DeserializeResult(StatementResultTypeInfo);
                break;

            case "error":
                throw CreateRemoteError(result.Error);

            default:
                throw new AhtolaException($"Remote request returned unexpected result type: {result.Type}");
        }

        ValidateOptionalTrailingClose(response, "Remote request");
        return statementResult;
    }

    private IReadOnlyList<RemoteStatementResult> ExtractBatchResults(
        RemotePipelineResponse response,
        int expectedCount,
        Action<int>? stepSucceeded,
        bool replicaPush = false,
        IReadOnlyDictionary<int, ReplicaPushConflictContext>? replayedChangeContexts = null)
    {
        var batch = ExtractBatchResultFromResponse(response, replicaPush);
        var statementResults = ProcessBatchResult(
            batch,
            expectedCount,
            stepSucceeded,
            replicaPush,
            replayedChangeContexts);

        ValidateOptionalTrailingClose(response, "Remote batch");
        return statementResults;
    }

    private static RemoteBatchResult ExtractBatchResultFromResponse(
        RemotePipelineResponse response,
        bool replicaPush)
    {
        if (response.Results.Count == 0)
            throw new AhtolaException("Remote batch returned no results.");

        var result = response.Results[0];
        switch (result.Type)
        {
            case "ok":
                if (result.Response is null)
                    throw new AhtolaException("Remote batch returned an empty ok response.");
                if (result.Response.Type != "batch")
                    throw new AhtolaException($"Remote batch returned unexpected response type: {result.Response.Type}");

                return result.Response.DeserializeResult(BatchResultTypeInfo);

            case "error":
                throw CreateRemoteError(result.Error, replicaPush);

            default:
                throw new AhtolaException($"Remote batch returned unexpected result type: {result.Type}");
        }
    }

    /// <summary>
    /// Shared by both transports: tracks replication indexes and projects Hrana step
    /// results/errors onto the caller's command list.
    /// </summary>
    private IReadOnlyList<RemoteStatementResult> ProcessBatchResult(
        RemoteBatchResult batch,
        int expectedCount,
        Action<int>? stepSucceeded,
        bool replicaPush,
        IReadOnlyDictionary<int, ReplicaPushConflictContext>? replayedChangeContexts)
    {
        UpdateReplicationIndex(batch.ReplicationIndex);
        foreach (var statementResult in batch.StepResults)
        {
            if (statementResult is not null)
                UpdateReplicationIndex(statementResult.ReplicationIndex);
        }

        return ExtractBatchStepResults(
            batch,
            expectedCount,
            stepSucceeded,
            replicaPush,
            replayedChangeContexts);
    }

    /// <summary>
    /// Tracks the highest batch/step <c>replication_index</c> watermark a libSQL (sqld) server
    /// reported, so later batches can ask a replica-backed server to serve reads at least that
    /// fresh. The pinned Hrana spec (<c>turso-src/serverless/PROTOCOL.md</c> section 7.2.6) now
    /// says clients MUST NOT interpret the value and Turso servers send <see langword="null"/>, so
    /// this is best-effort: a value that is not a non-negative integer (string or legacy number)
    /// is ignored rather than failing the request, and the previously tracked watermark is kept.
    /// </summary>
    private void UpdateReplicationIndex(JsonElement encodedIndex)
    {
        var parsed = encodedIndex.ValueKind switch
        {
            JsonValueKind.String => ulong.TryParse(
                encodedIndex.GetString(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var text)
                ? text
                : (ulong?)null,
            JsonValueKind.Number => encodedIndex.TryGetUInt64(out var number) ? number : (ulong?)null,
            _ => (ulong?)null,
        };
        if (parsed is not { } index)
            return;

        if (_replicationIndex is null || index > _replicationIndex.Value)
            _replicationIndex = index;
    }

    private static void ValidateOptionalTrailingClose(RemotePipelineResponse response, string operation)
    {
        if (response.Results.Count == 1)
            return;
        if (response.Results.Count > 2)
            throw new AhtolaException($"{operation} returned too many results.");

        var result = response.Results[1];
        switch (result.Type)
        {
            case "ok":
                if (result.Response?.Type != "close")
                    throw new AhtolaException($"{operation} returned unexpected response type: {result.Response?.Type}");
                break;

            case "error":
                break;

            default:
                throw new AhtolaException($"{operation} returned unexpected result type: {result.Type}");
        }
    }

    private static List<RemoteStatementResult> ExtractBatchStepResults(
        RemoteBatchResult batch,
        int expectedCount,
        Action<int>? stepSucceeded,
        bool replicaPush,
        IReadOnlyDictionary<int, ReplicaPushConflictContext>? replayedChangeContexts)
    {
        if (batch.StepErrors.Count != expectedCount || batch.StepResults.Count != expectedCount)
        {
            throw new AhtolaException(
                $"Remote batch returned an unexpected result shape: {batch.StepResults.Count} results, {batch.StepErrors.Count} errors, expected {expectedCount}.",
                replicaPush ? AhtolaReplicaPushFailureKind.InvalidLocalState : (AhtolaReplicaPushFailureKind?)null);
        }

        for (var i = 0; i < batch.StepErrors.Count; i++)
        {
            if (batch.StepErrors[i] is null && batch.StepResults[i] is not null)
                stepSucceeded?.Invoke(i);
        }

        for (var i = 0; i < batch.StepErrors.Count; i++)
        {
            if (batch.StepErrors[i] is { } error)
            {
                var context = replayedChangeContexts is not null
                    && replayedChangeContexts.TryGetValue(i, out var value)
                    ? value
                    : default;
                throw CreateRemoteError(
                    error,
                    replicaPush,
                    context.Kind,
                    context.LocalChangeSequence);
            }
        }

        var statementResults = new List<RemoteStatementResult>(expectedCount);
        for (var i = 0; i < batch.StepResults.Count; i++)
        {
            // BatchCond-skipped steps return null in both step arrays. Keep a zero-row placeholder
            // so results remain aligned with the caller's command indexes.
            statementResults.Add(batch.StepResults[i] ?? RemoteStatementResult.Skipped());
        }

        return statementResults;
    }

    private static void ValidateCloseResult(RemotePipelineResponse response)
    {
        foreach (var result in response.Results)
        {
            switch (result.Type)
            {
                case "ok":
                    if (result.Response?.Type is not "close")
                        throw new AhtolaException($"Remote close returned unexpected response type: {result.Response?.Type}");
                    break;

                case "error":
                    throw CreateRemoteError(result.Error);

                default:
                    throw new AhtolaException($"Remote close returned unexpected result type: {result.Type}");
            }
        }
    }

    private static AhtolaException CreateRemoteError(
        RemoteError? error,
        bool replicaPush = false,
        AhtolaReplicaConflictKind conflictKind = AhtolaReplicaConflictKind.Unknown,
        long? localChangeSequence = null)
    {
        var invalidLocalState = replicaPush ? AhtolaReplicaPushFailureKind.InvalidLocalState : (AhtolaReplicaPushFailureKind?)null;
        if (error is null)
            return new AhtolaRemoteSqlException("Remote SQL execution failed.", null, null, invalidLocalState);

        var errorMessage = error.Message ?? string.Empty;
        if (replicaPush && IsConflict(error))
        {
            return new AhtolaReplicaConflictException(
                $"Remote replica push conflicted: {errorMessage}",
                error.Code,
                conflictKind,
                localChangeSequence);
        }

        var message = string.IsNullOrWhiteSpace(error.Code)
            ? $"Remote SQL execution failed: {errorMessage}"
            : $"Remote SQL execution failed: {errorMessage} ({error.Code})";
        return new AhtolaRemoteSqlException(message, error.Code, errorMessage, invalidLocalState);
    }

    private static bool IsConflict(RemoteError error)
        => error.Code?.Contains("CONSTRAINT", StringComparison.OrdinalIgnoreCase) == true
           || error.Code?.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase) == true
           || error.Message?.Contains("conflict", StringComparison.OrdinalIgnoreCase) == true;

    private readonly record struct ReplicaPushConflictContext(
        AhtolaReplicaConflictKind Kind,
        long? LocalChangeSequence);

    private void UpdateSession(RemotePipelineResponse response, bool closeAfter)
    {
        UpdateBaseUrl(response.BaseUrl);

        _baton = closeAfter ? null : response.Baton;
    }

    private void UpdateCursorSession(RemoteCursorHeader header)
    {
        UpdateBaseUrl(header.BaseUrl);
        if (string.IsNullOrWhiteSpace(header.Baton))
            throw new AhtolaException("Remote cursor response did not include a baton.");
        _baton = header.Baton;
    }

    private void UpdateBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return;

        var endpoint = new Uri(_pipelineUri, baseUrl);
        var pipelinePath = _protocolVersion == RemoteProtocolVersion.V2
            ? "/v2/pipeline"
            : "/v3/pipeline";
        var pipelineUri = CreateProtocolUri(endpoint, pipelinePath);
        var cursorUri = CreateProtocolUri(endpoint, "/v3/cursor");
        AhtolaRemoteTransportSecurity.ValidateRedirectOrigin(
            _pipelineUri,
            pipelineUri,
            credentialsConfigured: CredentialValidationToken is not null || _remoteEncryptionKey is not null);
        AhtolaRemoteTransportSecurity.Validate(
            pipelineUri,
            CredentialValidationToken,
            remoteEncryptionConfigured: _remoteEncryptionKey is not null);
        _pipelineUri = pipelineUri;
        _cursorUri = cursorUri;
    }

    private async ValueTask FinishCursorAsync(
        bool successful,
        bool closeAfter,
        int commandTimeout)
    {
        try
        {
            if ((closeAfter || !successful) && _baton is not null)
            {
                var closeTimeout = successful
                    ? commandTimeout
                    : commandTimeout <= 0
                        ? 1
                        : Math.Min(commandTimeout, 1);
                try
                {
                    await CloseCursorSessionAsync(closeTimeout).ConfigureAwait(false);
                }
                catch
                {
                    ResetSession();
                }
            }
        }
        finally
        {
            ExitRequest();
        }

        if (!successful)
            ResetSession();
    }

    private async Task CloseCursorSessionAsync(int commandTimeout)
    {
        if (_baton is null)
            return;

        var request = new RemotePipelineRequest
        {
            Baton = _baton,
            Requests = [RemoteStreamRequest.Close()],
        };
        var response = await SendPipelineAsync(
                request,
                commandTimeout,
                CancellationToken.None,
                requestLeaseHeld: true)
            .ConfigureAwait(false);
        UpdateSession(response, closeAfter: false);
        ValidateCloseResult(response);
        _baton = null;
    }

    private void EnterRequest()
    {
        lock (_requestGate)
        {
            if (_requestInFlight)
            {
                throw new InvalidOperationException(
                    "A remote operation is already in progress on this connection. Complete or dispose the active reader first.");
            }
            _requestInFlight = true;
        }
    }

    private void ExitRequest()
    {
        lock (_requestGate)
            _requestInFlight = false;
    }

    private static (RemoteProtocolVersion Version, bool AllowV2Fallback) DetectProtocol(Uri endpoint)
    {
        var path = endpoint.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v2/pipeline", StringComparison.OrdinalIgnoreCase))
            return (RemoteProtocolVersion.V2, false);
        if (path.EndsWith("/v3/pipeline", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/v3/cursor", StringComparison.OrdinalIgnoreCase))
        {
            return (RemoteProtocolVersion.V3, false);
        }

        return (RemoteProtocolVersion.Unknown, true);
    }

    private static Uri CreateProtocolUri(Uri endpoint, string protocolPath)
    {
        var builder = new UriBuilder(endpoint)
        {
            Query = string.Empty,
            Fragment = string.Empty,
        };

        var path = builder.Path.TrimEnd('/');
        foreach (var suffix in new[] { "/v2/pipeline", "/v3/pipeline", "/v3/cursor" })
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^suffix.Length];
                break;
            }
        }

        builder.Path = string.IsNullOrEmpty(path)
            ? protocolPath
            : path + protocolPath;

        return builder.Uri;
    }

    private enum RemoteProtocolVersion
    {
        Unknown,
        V2,
        V3,
    }

    private sealed class RemotePipelineRequest
    {
        [JsonPropertyName("baton")]
        public string? Baton { get; init; }

        [JsonPropertyName("requests")]
        public List<RemoteStreamRequest> Requests { get; init; } = [];
    }

    private sealed class RemoteCursorRequest
    {
        [JsonPropertyName("baton")]
        public string? Baton { get; init; }

        [JsonPropertyName("batch")]
        public RemoteBatch Batch { get; init; } = new();
    }

    private sealed class RemoteStreamRequest
    {
        [JsonPropertyName("type")]
        public string Type { get; init; } = "";

        [JsonPropertyName("stmt")]
        public RemoteStatement? Statement { get; init; }

        [JsonPropertyName("batch")]
        public RemoteBatch? BatchRequest { get; init; }

        public static RemoteStreamRequest Execute(RemoteStatement statement)
        {
            return new RemoteStreamRequest
            {
                Type = "execute",
                Statement = statement,
            };
        }

        public static RemoteStreamRequest Batch(RemoteBatch batch)
        {
            return new RemoteStreamRequest
            {
                Type = "batch",
                BatchRequest = batch,
            };
        }

        public static RemoteStreamRequest Close()
        {
            return new RemoteStreamRequest
            {
                Type = "close",
            };
        }
    }

    [JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(RemotePipelineRequest))]
    [JsonSerializable(typeof(RemoteCursorRequest))]
    [JsonSerializable(typeof(RemotePipelineResponse))]
    [JsonSerializable(typeof(RemoteCursorHeader))]
    [JsonSerializable(typeof(RemoteCursorEntry))]
    [JsonSerializable(typeof(RemoteBatchResult))]
    [JsonSerializable(typeof(RemoteStatementResult))]
    [JsonSerializable(typeof(RemoteRequestValue))]
    private sealed partial class AhtolaRemoteJsonContext : JsonSerializerContext;

    /// <summary>
    /// Hrana HTTP <c>/v3/cursor</c> cursor: newline-delimited JSON entries streamed from
    /// a single HTTP response body.
    /// </summary>
    internal sealed class RemoteHttpCursor : RemoteCursor
    {
        private readonly AhtolaRemoteClient _owner;
        private readonly HttpResponseMessage _response;
        private readonly StreamReader _reader;
        private readonly int _commandTimeout;
        private readonly bool _closeAfter;
        private readonly Action<Exception>? _failureCallback;
        private bool _stepOpen;
        private bool _ownerFinished;
        private bool _failureReported;

        public RemoteHttpCursor(
            AhtolaRemoteClient owner,
            HttpResponseMessage response,
            Stream stream,
            int commandTimeout,
            bool closeAfter,
            Action<Exception>? failureCallback)
        {
            _owner = owner;
            _response = response;
            _reader = new StreamReader(
                stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 4096,
                leaveOpen: false);
            _commandTimeout = commandTimeout;
            _closeAfter = closeAfter;
            _failureCallback = failureCallback;
        }

        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            try
            {
                var headerLine = await ReadRequiredLineAsync(cancellationToken).ConfigureAwait(false);
                RemoteCursorHeader header;
                try
                {
                    header = JsonSerializer.Deserialize(
                                 headerLine,
                                 AhtolaRemoteJsonContext.Default.RemoteCursorHeader)
                             ?? throw new AhtolaException("Remote cursor returned an empty header.");
                }
                catch (JsonException exception)
                {
                    throw Malformed(exception.Message);
                }
                _owner.UpdateCursorSession(header);

                while (true)
                {
                    var entry = await ReadEntryAsync(cancellationToken).ConfigureAwait(false);
                    switch (entry.Type)
                    {
                        case "step_begin":
                            if (entry.Step != 0)
                                throw Malformed($"expected step 0 but received step {entry.Step?.ToString(CultureInfo.InvariantCulture) ?? "null"}");
                            _stepOpen = true;
                            Columns = entry.Columns
                                ?? throw Malformed("step_begin did not include cols");
                            return;

                        case "step_error":
                            var stepError = CreateRemoteError(entry.Error);
                            await CompleteAfterStepErrorAsync(stepError, cancellationToken).ConfigureAwait(false);
                            throw stepError;

                        case "error":
                            throw CreateRemoteError(entry.Error);

                        case "replication_index":
                            throw Malformed("cursor completed before step_begin");

                        case "row":
                        case "step_end":
                            throw Malformed($"{entry.Type} was received before step_begin");

                        default:
                            break;
                    }
                }
            }
            catch (Exception exception)
            {
                if (!Terminated)
                    await HandleFailureAsync(exception).ConfigureAwait(false);
                throw;
            }
        }

        protected override async ValueTask<List<RemoteResponseValue>?> FetchRowAsync(CancellationToken cancellationToken)
        {
            using var readCancellation = CreateReadCancellation(cancellationToken);
            var effectiveCancellationToken = readCancellation?.Token ?? cancellationToken;
            try
            {
                while (true)
                {
                    var entry = _stepOpen
                        ? await ReadEntryAsync(effectiveCancellationToken).ConfigureAwait(false)
                        : await ReadOptionalEntryAsync(effectiveCancellationToken).ConfigureAwait(false);
                    if (entry is null)
                    {
                        Terminated = true;
                        await FinishOwnerAsync(successful: true).ConfigureAwait(false);
                        return null;
                    }
                    switch (entry.Type)
                    {
                        case "row":
                            if (!_stepOpen)
                                throw Malformed("row was received outside a step");
                            var row = entry.Row ?? throw Malformed("row entry did not include row");
                            if (row.Count != Columns.Count)
                            {
                                throw Malformed(
                                    $"row contained {row.Count} values for {Columns.Count} columns");
                            }
                            return row;

                        case "step_end":
                            if (!_stepOpen)
                                throw Malformed("step_end was received outside a step");
                            _stepOpen = false;
                            RecordsAffected = checked((int)(entry.AffectedRowCount ?? 0));
                            break;

                        case "step_error":
                            _stepOpen = false;
                            var stepError = CreateRemoteError(entry.Error);
                            await CompleteAfterStepErrorAsync(stepError, effectiveCancellationToken).ConfigureAwait(false);
                            throw stepError;

                        case "error":
                            throw CreateRemoteError(entry.Error);

                        case "replication_index":
                            if (_stepOpen)
                                throw Malformed("cursor terminated before step_end");
                            Terminated = true;
                            await FinishOwnerAsync(successful: true).ConfigureAwait(false);
                            return null;

                        case "step_begin":
                            throw Malformed("cursor returned more than one step");

                        default:
                            break;
                    }
                }
            }
            catch (Exception exception)
            {
                if (!Terminated)
                    await HandleFailureAsync(exception).ConfigureAwait(false);
                throw;
            }
        }

        public override async ValueTask DisposeAsync()
        {
            if (Disposed)
                return;

            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!Terminated)
                {
                    if (await ReadRowAsync(cleanup.Token).ConfigureAwait(false) is null)
                        break;
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Disposed = true;
                _reader.Dispose();
                _response.Dispose();
                if (!_ownerFinished)
                    await FinishOwnerAsync(successful: Terminated).ConfigureAwait(false);
            }
        }

        private CancellationTokenSource? CreateReadCancellation(CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled && _commandTimeout <= 0)
                return null;

            var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_commandTimeout > 0)
                timeout.CancelAfter(TimeSpan.FromSeconds(_commandTimeout));
            return timeout;
        }

        private async Task<RemoteCursorEntry> ReadEntryAsync(CancellationToken cancellationToken)
        {
            var line = await ReadRequiredLineAsync(cancellationToken).ConfigureAwait(false);
            return DeserializeEntry(line);
        }

        private async Task<RemoteCursorEntry?> ReadOptionalEntryAsync(CancellationToken cancellationToken)
        {
            var line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                return null;
            if (string.IsNullOrWhiteSpace(line))
                throw Malformed("response contained an empty frame");
            return DeserializeEntry(line);
        }

        private static RemoteCursorEntry DeserializeEntry(string line)
        {
            try
            {
                var entry = JsonSerializer.Deserialize(
                    line,
                    AhtolaRemoteJsonContext.Default.RemoteCursorEntry);
                if (entry is null || string.IsNullOrWhiteSpace(entry.Type))
                    throw Malformed("entry did not include type");
                return entry;
            }
            catch (JsonException exception)
            {
                throw Malformed(exception.Message);
            }
        }

        private async Task CompleteAfterStepErrorAsync(
            AhtolaException stepError,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                var entry = await ReadEntryAsync(cancellationToken).ConfigureAwait(false);
                switch (entry.Type)
                {
                    case "replication_index":
                        Terminated = true;
                        await FinishOwnerAsync(successful: true).ConfigureAwait(false);
                        return;

                    case "error":
                        throw CreateRemoteError(entry.Error);

                    case "step_begin":
                    case "row":
                    case "step_end":
                    case "step_error":
                        throw Malformed($"unexpected {entry.Type} after step_error");

                    default:
                        break;
                }
            }
        }

        private async Task<string> ReadRequiredLineAsync(CancellationToken cancellationToken)
        {
            var line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                throw Malformed("response ended before the replication_index terminator");
            if (string.IsNullOrWhiteSpace(line))
                throw Malformed("response contained an empty frame");
            return line;
        }

        private async Task HandleFailureAsync(Exception failure)
        {
            if (Disposed)
                return;

            Disposed = true;
            _reader.Dispose();
            _response.Dispose();
            await FinishOwnerAsync(successful: false).ConfigureAwait(false);
            if (!_failureReported)
            {
                _failureReported = true;
                _failureCallback?.Invoke(failure);
            }
        }

        private async ValueTask FinishOwnerAsync(bool successful)
        {
            if (_ownerFinished)
                return;
            _ownerFinished = true;
            await _owner
                .FinishCursorAsync(successful, _closeAfter, _commandTimeout)
                .ConfigureAwait(false);
        }
    }
}

internal sealed class RemoteReaderExecution
{
    private RemoteReaderExecution(
        RemoteStatementResult? bufferedResult,
        RemoteCursor? cursor,
        AhtolaSchemaCollections.ReaderSchemaSource? schemaSource = null)
    {
        BufferedResult = bufferedResult;
        Cursor = cursor;
        SchemaSource = schemaSource;
    }

    public RemoteStatementResult? BufferedResult { get; }

    public RemoteCursor? Cursor { get; }

    public AhtolaSchemaCollections.ReaderSchemaSource? SchemaSource { get; }

    public static RemoteReaderExecution FromBuffered(RemoteStatementResult result)
        => new(result, null);

    public static RemoteReaderExecution FromCursor(RemoteCursor cursor)
        => new(null, cursor);

    public RemoteReaderExecution WithSchemaSource(AhtolaSchemaCollections.ReaderSchemaSource? schemaSource)
        => new(BufferedResult, Cursor, schemaSource);
}

internal sealed class RemoteCursorHeader
{
    [JsonPropertyName("baton")]
    public string? Baton { get; init; }

    [JsonPropertyName("base_url")]
    public string? BaseUrl { get; init; }
}

internal sealed class RemoteCursorEntry
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    [JsonPropertyName("step")]
    public int? Step { get; init; }

    [JsonPropertyName("cols")]
    public List<RemoteColumn>? Columns { get; init; }

    [JsonPropertyName("row")]
    public List<RemoteResponseValue>? Row { get; init; }

    [JsonPropertyName("affected_row_count")]
    public ulong? AffectedRowCount { get; init; }

    [JsonPropertyName("last_insert_rowid")]
    public JsonElement LastInsertRowId { get; init; }

    [JsonPropertyName("error")]
    public RemoteError? Error { get; init; }
}

internal sealed class RemotePipelineResponse
{
    [JsonPropertyName("baton")]
    public string? Baton { get; init; }

    [JsonPropertyName("base_url")]
    public string? BaseUrl { get; init; }

    [JsonPropertyName("results")]
    public List<RemoteStreamResult> Results { get; init; } = [];
}

internal sealed class RemoteStreamResult
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    [JsonPropertyName("response")]
    public RemoteStreamResponse? Response { get; init; }

    [JsonPropertyName("error")]
    public RemoteError? Error { get; init; }
}

internal sealed class RemoteStreamResponse
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    [JsonPropertyName("result")]
    public JsonElement Result { get; init; }

    public T DeserializeResult<T>(JsonTypeInfo<T> typeInfo)
    {
        if (Result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new AhtolaException($"Remote response {Type} did not include a result.");

        return AhtolaRemoteClient.DeserializeRemoteResult(Result, typeInfo);
    }
}

internal sealed class RemoteError
{
    /// <summary>
    /// Nullable so an absent <c>message</c> is distinguishable from an empty one: the Hrana
    /// specs make it mandatory, and the WebSocket receive path faults the generation when it
    /// is missing rather than reporting an empty SQL error to the caller.
    /// </summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("code")]
    public string? Code { get; init; }
}

internal sealed class AhtolaRemoteSqlException : AhtolaException
{
    public AhtolaRemoteSqlException(
        string message,
        string? remoteErrorCode,
        string? remoteErrorMessage,
        AhtolaReplicaPushFailureKind? replicaPushFailureKind = null)
        : base(message, replicaPushFailureKind)
    {
        RemoteErrorCode = remoteErrorCode;
        RemoteErrorMessage = remoteErrorMessage;
    }

    public string? RemoteErrorCode { get; }

    public string? RemoteErrorMessage { get; }

    public bool IsStreamExpired
        => RemoteErrorCode is not null
               && (RemoteErrorCode.Equals("STREAM_EXPIRED", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorCode.Equals("STREAM_NOT_FOUND", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorCode.Equals("BATON_EXPIRED", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorCode.Equals("HRANA_STREAM_EXPIRED", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorCode.Equals("HRANA_STREAM_NOT_FOUND", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorCode.Equals("BA_STREAM_EXPIRED", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorCode.Equals("BA_STREAM_NOT_FOUND", StringComparison.OrdinalIgnoreCase))
           || RemoteErrorMessage is not null
               && (RemoteErrorMessage.Contains("stream expired", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorMessage.Contains("stream has expired", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorMessage.Contains("stream not found", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorMessage.Contains("baton expired", StringComparison.OrdinalIgnoreCase)
                   || RemoteErrorMessage.Contains("baton has expired", StringComparison.OrdinalIgnoreCase));
}

internal sealed class RemoteBatchResult
{
    [JsonPropertyName("step_results")]
    public List<RemoteStatementResult?> StepResults { get; init; } = [];

    [JsonPropertyName("step_errors")]
    public List<RemoteError?> StepErrors { get; init; } = [];

    [JsonPropertyName("replication_index")]
    public JsonElement ReplicationIndex { get; init; }
}

internal sealed class RemoteStatementResult
{
    public static RemoteStatementResult Skipped() => new();

    [JsonPropertyName("cols")]
    public List<RemoteColumn> Columns { get; init; } = [];

    [JsonPropertyName("rows")]
    public List<List<RemoteResponseValue>> Rows { get; init; } = [];

    [JsonPropertyName("affected_row_count")]
    public ulong AffectedRowCount { get; init; }

    [JsonPropertyName("last_insert_rowid")]
    public JsonElement LastInsertRowId { get; init; }

    [JsonPropertyName("replication_index")]
    public JsonElement ReplicationIndex { get; init; }
}

internal sealed class RemoteColumn
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("decltype")]
    public string? DeclType { get; init; }
}

internal sealed class RemoteResponseValue
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    [JsonPropertyName("value")]
    public JsonElement Value { get; init; }

    [JsonPropertyName("base64")]
    public string? Base64 { get; init; }

    public object ToClrValue()
    {
        return Type switch
        {
            "null" => DBNull.Value,
            "integer" => ParseInteger(),
            "float" => ParseFloat(),
            "text" => Value.GetString() ?? string.Empty,
            "blob" => DecodeBase64(Base64 ?? string.Empty),
            _ => throw new AhtolaException($"Remote response returned unsupported value type: {Type}"),
        };
    }

    public long GetInt64()
    {
        return Type switch
        {
            "integer" => ParseInteger(),
            "float" => checked((long)ParseFloat()),
            "text" => long.Parse(Value.GetString() ?? "", CultureInfo.InvariantCulture),
            _ => throw new InvalidCastException($"Cannot convert remote {Type} value to Int64."),
        };
    }

    public double GetDouble()
    {
        return Type switch
        {
            "float" => ParseFloat(),
            "integer" => ParseInteger(),
            "text" => double.Parse(Value.GetString() ?? "", CultureInfo.InvariantCulture),
            _ => throw new InvalidCastException($"Cannot convert remote {Type} value to Double."),
        };
    }

    public decimal GetDecimal()
    {
        return Type switch
        {
            // Format through "G15" instead of Convert.ToDecimal(double): .NET 11 changed
            // double-to-decimal conversion to keep the exact binary expansion, while SQLite
            // REAL-to-decimal semantics round to 15 significant digits.
            "float" => decimal.Parse(ParseFloat().ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture),
            "integer" => ParseInteger(),
            "text" => decimal.Parse(Value.GetString() ?? "", CultureInfo.InvariantCulture),
            _ => throw new InvalidCastException($"Cannot convert remote {Type} value to Decimal."),
        };
    }

    private long ParseInteger()
    {
        return Value.ValueKind == JsonValueKind.String
            ? long.Parse(Value.GetString() ?? "", CultureInfo.InvariantCulture)
            : Value.GetInt64();
    }

    private double ParseFloat()
    {
        return Value.ValueKind == JsonValueKind.String
            ? double.Parse(Value.GetString() ?? "", CultureInfo.InvariantCulture)
            : Value.GetDouble();
    }

    private static byte[] DecodeBase64(string value)
    {
        var padding = value.Length % 4;
        if (padding != 0)
            value = value.PadRight(value.Length + 4 - padding, '=');

        return Convert.FromBase64String(value);
    }
}
