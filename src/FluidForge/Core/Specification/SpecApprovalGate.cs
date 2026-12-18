using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluidForge.Core.ControlRoom;

namespace FluidForge.Core.Specification
{
    /// <summary>Approval state of a specification fingerprint.</summary>
    public enum SpecApprovalState
    {
        Unapproved,
        Approved,
        Rejected
    }

    /// <summary>
    /// Phase 6 (6A.5, plan §2a.3): with <c>SpecChangePolicy = ApprovalRequired</c> the runner pauses before the next
    /// evaluation while the specification in effect is not approved. Approve (or Acknowledge) in the Control Room →
    /// the run continues; Reject → the run stops cleanly, because the specification in effect cannot change inside a
    /// running process (revert the project files and start a new run).
    ///
    /// <para>
    /// While paused the runner writes <c>spec-pause.json</c> into the working directory so the Control Room shows the
    /// state <c>PausedForApproval</c>. Approvals are read from <c>.control-room/approvals.json</c> (written by
    /// <c>studio/</c>). The runner cannot tell who wrote an entry; the Control Room can: it records its own decisions
    /// in a register outside the repository and shows every other entry red (tamper-evident, not tamper-proof).
    /// </para>
    /// </summary>
    public sealed class SpecApprovalGate
    {
        public const string PauseFileName = "spec-pause.json";

        private readonly string? _projectDirectory;
        private readonly string _workingDirectory;
        private readonly string _fingerprint;
        private readonly string _version;
        private readonly bool _required;
        private readonly Action<TimeSpan> _sleep;
        private readonly TimeSpan _pollInterval;
        private bool _approved;

        /// <summary>Number of polls performed while paused (for tests and logging).</summary>
        public int Polls { get; private set; }

        public SpecApprovalGate(
            string? projectDirectory, string workingDirectory, string fingerprint, string version, string? policy,
            bool initiallyApproved, Action<TimeSpan>? sleep = null, TimeSpan? pollInterval = null)
        {
            _projectDirectory = projectDirectory;
            _workingDirectory = workingDirectory;
            _fingerprint = fingerprint;
            _version = version;
            _required = SpecChangePolicies.IsApprovalRequired(policy);
            _approved = initiallyApproved;
            _sleep = sleep ?? (t => System.Threading.Thread.Sleep(t));
            _pollInterval = pollInterval ?? TimeSpan.FromSeconds(10);
        }

        public bool IsPaused => _required && !_approved;

        /// <summary>Latest human decision for <paramref name="fingerprint"/> in <c>approvals.json</c>.</summary>
        public static SpecApprovalState StateOf(string? projectDirectory, string fingerprint)
        {
            SpecApproval? last = ControlRoomFiles.ReadApprovals(projectDirectory).Decisions
                .LastOrDefault(d => string.Equals(d.Fingerprint, fingerprint, StringComparison.Ordinal));
            if (last == null) return SpecApprovalState.Unapproved;
            return string.Equals(last.Decision, ApprovalDecisions.Reject, StringComparison.OrdinalIgnoreCase)
                ? SpecApprovalState.Rejected
                : SpecApprovalState.Approved;
        }

        /// <summary>Called before every evaluation. Returns immediately unless the policy requires an approval.</summary>
        public void WaitIfRequired()
        {
            if (!_required) return;
            if (_approved)
            {
                // A rejection recorded after the run started still stops it at the next evaluation.
                if (StateOf(_projectDirectory, _fingerprint) != SpecApprovalState.Rejected) return;
                _approved = false;
            }

            bool announced = false;
            while (true)
            {
                SpecApprovalState state = StateOf(_projectDirectory, _fingerprint);
                if (state == SpecApprovalState.Approved)
                {
                    _approved = true;
                    TryDeletePauseFile();
                    Console.WriteLine($"[SPEC] Specification {_version} approved — continuing.");
                    return;
                }
                if (state == SpecApprovalState.Rejected)
                {
                    WritePauseFile("Rejected");
                    throw new InvalidOperationException(
                        $"[SPEC] Specification {_version} ({Short(_fingerprint)}) was rejected in the Control Room. The run stops here. "
                        + "Revert the project to an approved specification and start a new run.");
                }

                if (!announced)
                {
                    WritePauseFile("PausedForApproval");
                    SimulationLog.PrintBanner(
                        $"PAUSED FOR APPROVAL: SPECIFICATION {_version}",
                        "SpecChangePolicy = ApprovalRequired and this specification version is not approved.",
                        "Approve or reject it in the Control Room (.control-room/approvals.json).");
                    announced = true;
                }

                Polls++;
                _sleep(_pollInterval);
            }
        }

        private void WritePauseFile(string state)
        {
            try
            {
                Directory.CreateDirectory(_workingDirectory);
                File.WriteAllText(Path.Combine(_workingDirectory, PauseFileName), JsonSerializer.Serialize(new
                {
                    State = state,
                    SpecVersion = _version,
                    Fingerprint = _fingerprint,
                    SinceUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (IOException) { /* best effort */ }
        }

        private void TryDeletePauseFile()
        {
            try { File.Delete(Path.Combine(_workingDirectory, PauseFileName)); }
            catch (IOException) { /* best effort */ }
        }

        private static string Short(string fingerprint) => fingerprint.Length > 19 ? fingerprint.Substring(0, 19) : fingerprint;
    }
}
