using OpenVisionLab.Integration.Contracts;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>
    /// Explicit local bootstrap, not a wire envelope. Start the normal product with
    /// --integration-review-inbox &lt;config.json&gt;. JSON uses camelCase properties:
    /// schema="ovl.labeling-review-inbox/1.0", exchangeRoot, workspaceRoot,
    /// consumerBuild, productAssemblySha256; optional listenAddress/listenPort/sharedKeyPath.
    /// The release/test coordinator supplies the build identity and hash of the actual
    /// product DLL. Identity is never inferred from an incoming Handoff or current Git state.
    /// Without listener settings the same inbox accepts existing local-file transfers.
    /// Results remain in the receiver exchange for the sender's existing PullTransaction path;
    /// this owner never pushes/retransmits a result to a peer.
    /// </summary>
    public sealed record LabelingIntegrationReviewInboxConfiguration(string Schema, string ExchangeRoot,
        string WorkspaceRoot, IntegrationApplicationIdentity ConsumerBuild, string ProductAssemblySha256,
        string ListenAddress = null, int ListenPort = 0, string SharedKeyPath = null);

    public readonly record struct C3DGridCell(int Row, int Column);

    public sealed record C3DReviewReturn(C3DReviewSourceIdentity Source, int Revision, string ReviewSha256,
        string LabelBookSha256, string DefectCode, ImmutableArray<C3DGridCell> Added, ImmutableArray<C3DGridCell> Removed);

    internal enum C3DCellChange { None, Added, Removed }

    internal sealed class C3DReviewComparison
    {
        private readonly BitArray original;

        internal C3DReviewComparison(C3DReviewCandidate candidate)
        {
            original = new BitArray(candidate.Source.SampleCount);
            foreach (var cell in candidate.Region.Cells)
                original[cell.Row * candidate.Source.Width + cell.Column] = true;
        }

        internal C3DCellChange At(int index, bool saved) => original[index] == saved ? C3DCellChange.None
            : saved ? C3DCellChange.Added : C3DCellChange.Removed;
    }

    public sealed class LabelingIntegrationReviewInbox : IAsyncDisposable
    {
        public const string Argument = "--integration-review-inbox";
        private readonly HashSet<Guid> attempted = new();
        private readonly HashSet<string> reported = new(StringComparer.Ordinal);
        private readonly object c3dAdmissionGate = new();
        private readonly Dictionary<Guid, string> c3dHandoffDigests = new();
        private readonly LabelingIntegrationTcpExchange transport;
        private bool disposed;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };

        private LabelingIntegrationReviewInbox(LabelingIntegrationReviewInboxConfiguration configuration,
            LabelingIntegrationTcpExchange transport)
        {
            Configuration = configuration;
            this.transport = transport;
        }

        public LabelingIntegrationReviewInboxConfiguration Configuration { get; }

        public static string GetConfigurationPath(IReadOnlyList<string> arguments)
        {
            if (arguments == null || !arguments.Contains(Argument, StringComparer.Ordinal)) return null;
            if (arguments.Count != 2 || arguments[0] != Argument || string.IsNullOrWhiteSpace(arguments[1]))
                throw new ArgumentException("Use --integration-review-inbox <config.json> as the only product launch option.");
            return Path.GetFullPath(arguments[1]);
        }

        public static async Task<LabelingIntegrationReviewInbox> StartAsync(string configurationPath,
            CancellationToken cancellationToken = default)
        {
            string path = Path.GetFullPath(configurationPath);
            path = LabelingIntegrationExchange.RequireContainedPath(Path.GetDirectoryName(path), Path.GetFileName(path));
            LabelingIntegrationFileSnapshot bytes = LabelingIntegrationFileSnapshot.Read(path);
            if (bytes.ByteLength > 65536) throw new InvalidDataException("Review inbox configuration is too large.");
            LabelingIntegrationReviewInboxConfiguration config = JsonSerializer.Deserialize<LabelingIntegrationReviewInboxConfiguration>(bytes.GetBytes(), JsonOptions);
            if (config?.Schema != "ovl.labeling-review-inbox/1.0" || config.ConsumerBuild?.ApplicationId != LabelingIntegrationExchange.ApplicationId
                || string.IsNullOrWhiteSpace(config.ExchangeRoot) || string.IsNullOrWhiteSpace(config.WorkspaceRoot)
                || !Path.IsPathFullyQualified(config.ExchangeRoot) || !Path.IsPathFullyQualified(config.WorkspaceRoot))
                throw new InvalidDataException("Review inbox requires an explicit build identity and absolute exchange/workspace roots.");
            Assembly product = typeof(LabelingIntegrationReviewInbox).Assembly;
            string version = product.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            using (FileStream assemblyFile = File.OpenRead(product.Location))
            {
                string digest = Convert.ToHexString(SHA256.HashData(assemblyFile));
                if (!string.Equals(digest, config.ProductAssemblySha256, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(version, config.ConsumerBuild.ApplicationVersion, StringComparison.Ordinal))
                    throw new InvalidDataException("Configured build identity does not match the loaded product assembly/version.");
            }
            string exchange = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.ExchangeRoot));
            string workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.WorkspaceRoot));
            if (exchange.Equals(workspace, StringComparison.OrdinalIgnoreCase)
                || exchange.StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || workspace.StartsWith(exchange + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Exchange and review workspaces must have separate roots.");
            LabelingIntegrationExchange.RequireContainedPath(exchange, IntegrationTransactionLayout.TransactionsDirectoryName);
            LabelingIntegrationExchange.RequireContainedPath(workspace, "probe");
            LabelingIntegrationTcpExchange transport = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(config.ListenAddress))
                {
                    if (!IPAddress.TryParse(config.ListenAddress, out IPAddress address)
                        || config.ListenPort is < 1 or > 65535 || !Path.IsPathFullyQualified(config.SharedKeyPath ?? string.Empty))
                        throw new InvalidDataException("TCP inbox requires a numeric listen address, port and absolute binary shared-key file.");
                    string keyPath = Path.GetFullPath(config.SharedKeyPath);
                    keyPath = LabelingIntegrationExchange.RequireContainedPath(Path.GetDirectoryName(keyPath), Path.GetFileName(keyPath));
                    using var keyFile = new FileStream(keyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (keyFile.Length is < 32 or > 4096) throw new InvalidDataException("Invalid integration shared-key length.");
                    byte[] key = new byte[checked((int)keyFile.Length)];
                    keyFile.ReadExactly(key);
                    try
                    {
                        if (key.Length is < 32 or > 4096) throw new InvalidDataException("Invalid integration shared-key length.");
                        transport = new LabelingIntegrationTcpExchange(exchange, key);
                        await transport.StartAsync(address, config.ListenPort, cancellationToken).ConfigureAwait(false);
                    }
                    finally { CryptographicOperations.ZeroMemory(key); }
                }
                else if (config.ListenPort != 0 || !string.IsNullOrWhiteSpace(config.SharedKeyPath))
                    throw new InvalidDataException("Partial TCP listener configuration is not accepted.");
                return new LabelingIntegrationReviewInbox(config with { ExchangeRoot = exchange, WorkspaceRoot = workspace }, transport);
            }
            catch
            {
                if (transport != null) await transport.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        // Called on the Shell dispatcher. A declined/broken request is not repeatedly opened;
        // explicit Retry admits it again after the operator resolves the Recipe or file problem.
        public IReadOnlyList<Guid> Discover(Action<string> report)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            string root = LabelingIntegrationExchange.RequireContainedPath(Configuration.ExchangeRoot, IntegrationTransactionLayout.TransactionsDirectoryName);
            if (!Directory.Exists(root)) return Array.Empty<Guid>();
            var found = new List<Guid>();
            foreach (string directory in Directory.EnumerateDirectories(root).OrderBy(value => value, StringComparer.Ordinal))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "D", out Guid id) || attempted.Contains(id)) continue;
                try
                {
                    lock (c3dAdmissionGate)
                    {
                        if (c3dHandoffDigests.ContainsKey(id)) continue;
                    }
                    string handoffPath = LabelingIntegrationExchange.RequireContainedPath(root, id.ToString("D") + "/" + IntegrationTransactionLayout.HandoffFileName);
                    if (!File.Exists(handoffPath)) continue; // TCP transfer has not yet committed the Handoff.
                    if (new FileInfo(handoffPath).Length > 1024 * 1024) throw new InvalidDataException("Handoff envelope is too large.");
                    IntegrationHandoffV2 handoff = LabelingIntegrationExchange.ReadHandoffEnvelope(Configuration.ExchangeRoot, id);
                    if (handoff.Context.ConsumerBuild.ApplicationId != LabelingIntegrationExchange.ApplicationId
                        || LabelingIntegrationExchange.HasC3DReviewMarker(handoff)) continue;
                    bool hasResult = File.Exists(LabelingIntegrationExchange.RequireContainedPath(directory, IntegrationTransactionLayout.ResultFileName));
                    bool retained = Directory.Exists(LabelingIntegrationExchange.RequireContainedPath(Configuration.WorkspaceRoot, id.ToString("D")));
                    if (hasResult && retained && IsConfirmed(id, directory)) continue;
                    if (!hasResult || retained)
                    {
                        // A partial/busy transfer is not an attempted review. Retry discovery after
                        // all immutable input bytes pass the existing validator and build correlation.
                        LabelingIntegrationExchange.ReadReviewInput(Configuration.ExchangeRoot, id, Configuration.ConsumerBuild);
                        lock (c3dAdmissionGate)
                        {
                            if (c3dHandoffDigests.ContainsKey(id)) continue;
                            found.Add(id);
                        }
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is ArgumentException
                    || ex is JsonException || ex is IntegrationContractException)
                {
                    if (reported.Add(id.ToString("D") + ":" + ex.Message)) report?.Invoke("왕복 요청 확인 실패: " + id + " · " + ex.Message);
                }
            }
            return found;
        }

        /// <summary>Enumerates verified C3D candidates on demand without retaining their grids in the inbox.</summary>
        public IEnumerable<C3DReviewCandidate> DiscoverC3D(Action<string> report = null)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            string root = LabelingIntegrationExchange.RequireContainedPath(Configuration.ExchangeRoot, IntegrationTransactionLayout.TransactionsDirectoryName);
            if (!Directory.Exists(root)) yield break;

            foreach (string directory in Directory.EnumerateDirectories(root).OrderBy(value => value, StringComparer.Ordinal))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "D", out Guid id) || id == Guid.Empty)
                    continue;
                C3DReviewCandidate candidate = null;
                try
                {
                    string handoffPath = LabelingIntegrationExchange.RequireContainedPath(directory, IntegrationTransactionLayout.HandoffFileName);
                    if (File.Exists(handoffPath))
                        candidate = ReadC3D(id, discovering: true);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
                    or ArgumentException or JsonException or Newtonsoft.Json.JsonException or IntegrationContractException)
                {
                    report?.Invoke($"C3D review request {id:D}: {exception.Message}");
                }
                if (candidate != null) yield return candidate;
            }
        }

        public C3DReviewCandidate ReadC3D(Guid transactionId) => ReadC3D(transactionId, discovering: false);

        /// <summary>Read the pinned latest review as a row-major delta from the original candidate, without publishing a result.</summary>
        public C3DReviewReturn ReadC3DReviewReturn(Guid transactionId, string recipeName, int expectedRevision, string expectedReviewSha256)
        {
            C3DReviewCandidate candidate = ReadC3D(transactionId);
            var source = C3DReviewSourceIdentity.From(candidate, recipeName);
            var book = C3DReviewRevisionStore.LoadBook(recipeName)
                ?? throw new InvalidDataException("The C3D review requires the recipe's pinned label book.");
            var file = C3DReviewRevisionStore.ReadLatest(Configuration.WorkspaceRoot, source, candidate.Source, book);
            if (file == null || file.Review.Revision != expectedRevision
                || !file.Sha256.Equals(expectedReviewSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The requested C3D review is missing or no longer current.");

            C3DGridCell Cell(int index) => new(index / source.Width, index % source.Width);
            var comparison = new C3DReviewComparison(candidate);
            var saved = new BitArray(candidate.Source.SampleCount);
            var added = ImmutableArray.CreateBuilder<C3DGridCell>();
            foreach (int index in file.Review.Cells)
            {
                saved[index] = true;
                if (comparison.At(index, true) == C3DCellChange.Added)
                    added.Add(Cell(index));
            }
            var removed = candidate.Region.Cells.Select(cell => cell.Row * source.Width + cell.Column)
                .Where(index => comparison.At(index, saved[index]) == C3DCellChange.Removed).Order().Select(Cell);
            return new C3DReviewReturn(source, file.Review.Revision, file.Sha256, book.RevisionSha256,
                file.Review.Defect.Code, added.ToImmutable(), removed.ToImmutableArray());
        }

        private C3DReviewCandidate ReadC3D(Guid transactionId, bool discovering)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var (directory, path, envelope) = LabelingIntegrationExchange.CaptureC3DReviewHandoff(Configuration.ExchangeRoot, transactionId);
            lock (c3dAdmissionGate)
            {
                CheckC3DHandoffDigest(transactionId, envelope.Sha256);
            }
            IntegrationHandoffV2 handoff = LabelingIntegrationExchange.ParseReviewHandoff(envelope, transactionId);
            if (discovering && (!LabelingIntegrationExchange.HasC3DReviewMarker(handoff)
                || handoff.Context.ConsumerBuild.ApplicationId != LabelingIntegrationExchange.ApplicationId))
                return null;

            C3DReviewCandidate candidate = LabelingIntegrationExchange.ReadC3DReviewInput(
                directory, path, envelope, handoff, Configuration.ConsumerBuild);
            lock (c3dAdmissionGate)
            {
                CheckC3DHandoffDigest(transactionId, envelope.Sha256);
                c3dHandoffDigests[transactionId] = envelope.Sha256;
            }
            return candidate;
        }

        private void CheckC3DHandoffDigest(Guid transactionId, string handoffSha256)
        {
            if (c3dHandoffDigests.TryGetValue(transactionId, out string knownDigest) && knownDigest != handoffSha256)
            {
                c3dHandoffDigests[transactionId] = null;
                throw new InvalidDataException("The accepted C3D handoff changed and is quarantined for this inbox session.");
            }
        }

        public void MarkAttempted(Guid transactionId) => attempted.Add(transactionId);
        public void Retry(Guid transactionId) => attempted.Remove(transactionId);

        private bool IsConfirmed(Guid id, string transactionDirectory)
        {
            string checkpoint = LabelingIntegrationExchange.RequireContainedPath(Configuration.WorkspaceRoot,
                id.ToString("D") + "/review-session.json");
            if (!File.Exists(checkpoint)) return false;
            if (new FileInfo(checkpoint).Length > 65536) throw new InvalidDataException("Review checkpoint is too large.");
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(checkpoint));
            if (!document.RootElement.TryGetProperty("ConfirmedResultSha256", out JsonElement value)
                || value.ValueKind != JsonValueKind.String) return false;
            IntegrationResultV2 result = IntegrationContractJson.DeserializeResultV2(LabelingIntegrationFileSnapshot.Read(
                LabelingIntegrationExchange.RequireContainedPath(transactionDirectory, IntegrationTransactionLayout.ResultFileName)).GetBytes());
            return string.Equals(value.GetString(), Convert.ToHexString(SHA256.HashData(
                IntegrationContractJson.SerializeCanonical(result))), StringComparison.Ordinal);
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            if (transport != null) await transport.DisposeAsync().ConfigureAwait(false);
        }
    }
}
