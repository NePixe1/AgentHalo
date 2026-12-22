using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using DrawingColor = System.Drawing.Color;
using MediaColor = System.Windows.Media.Color;
using MediaBrush = System.Windows.Media.Brush;
using MediaPen = System.Windows.Media.Pen;
using MediaPoint = System.Windows.Point;

namespace CodexHalo
{
public sealed class HaloWindow : Window
    {
        private const double HaloSize = 112;
        private static readonly int[] HaloScalePresets = { 75, 100, 125 };
        private readonly HaloSettings settings;
        private readonly CodexSessionMonitor monitor;
        private readonly ClaudeHookStatusMonitor claudeMonitor;
        private readonly ClaudeTranscriptSessionMonitor claudeTranscriptMonitor;
        private readonly GrokHookStatusMonitor grokMonitor;
        private readonly PiStatusMonitor piMonitor;
        private readonly OpenCodeMonitor openCodeMonitor = new OpenCodeMonitor();
        private readonly WorkBuddyMonitor workBuddyMonitor = new WorkBuddyMonitor();
        private readonly DeepSeekMonitor deepSeekMonitor = new DeepSeekMonitor();
        private Forms.ToolStripMenuItem deepSeekAgentItem;
        private Forms.ToolStripMenuItem enabledDeepSeekAgentItem;
        private readonly AntigravityMonitor antigravityMonitor = new AntigravityMonitor();
        private Forms.ToolStripMenuItem antigravityAgentItem;
        private Forms.ToolStripMenuItem enabledAntigravityAgentItem;
        private Forms.ToolStripMenuItem workBuddyAgentItem;
        private Forms.ToolStripMenuItem enabledWorkBuddyAgentItem;
        private Forms.ToolStripMenuItem openCodeAgentItem;
        private Forms.ToolStripMenuItem enabledOpenCodeAgentItem;
        private readonly PiRuntimeMonitor piRuntimeMonitor;
        private readonly AttentionAutoSwitch attentionAutoSwitch = new AttentionAutoSwitch();
        private readonly BackgroundHookAttentionReader backgroundHookAttention = new BackgroundHookAttentionReader();
        private Task<List<AggregateSnapshot>> pendingHookAttention;
        private DateTime hookAttentionStartedUtc;
        private DateTime nextAttentionPollUtc;
        private readonly HaloVisual visual;
        private readonly DetailsWindow details;
        private readonly Forms.NotifyIcon tray;
        private readonly DispatcherTimer foregroundTimer;
        private readonly DispatcherTimer hoverHideTimer;
        private readonly DispatcherTimer performanceTimer;
        private AggregateSnapshot aggregate;
        private AggregateSnapshot displayAggregate;
        private MediaPoint dragStart;
        private MediaPoint windowStart;
        private bool dragging;
        private bool moved;
        private HaloState? demoState;
        private ErrorPresentation? demoErrorPresentation;
        private bool codexWasForeground;
        private bool? lastCodexRunning;
        private bool? lastGrokPresent;
        private bool? lastPiPresent;
        private DateTime activeErrorUtc;
        private DateTime errorDimmedUtc;
        private ErrorPresentation errorPresentation = ErrorPresentation.Flashing;
        private Forms.ToolStripMenuItem codexAgentItem;
        private Forms.ToolStripMenuItem claudeAgentItem;
        private Forms.ToolStripMenuItem grokAgentItem;
        private Forms.ToolStripMenuItem piAgentItem;
        private Forms.ToolStripMenuItem enabledCodexAgentItem;
        private Forms.ToolStripMenuItem enabledClaudeAgentItem;
        private Forms.ToolStripMenuItem enabledGrokAgentItem;
        private Forms.ToolStripMenuItem enabledPiAgentItem;

        public HaloWindow(HaloSettings appSettings)
        {
            settings = appSettings;
            ConfigureLocalization(settings);
            double initialSize = SizeForScale(settings.HaloScalePercent);
            Width = initialSize;
            Height = initialSize;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = settings.AlwaysOnTop;
            Title = "Agent Halo";

            visual = new HaloVisual();
            Grid hitSurface = new Grid();
            hitSurface.Background = System.Windows.Media.Brushes.Transparent;
            Border centerHitSurface = new Border();
            centerHitSurface.Width = 64;
            centerHitSurface.Height = 64;
            centerHitSurface.CornerRadius = new CornerRadius(32);
            centerHitSurface.HorizontalAlignment = HorizontalAlignment.Center;
            centerHitSurface.VerticalAlignment = VerticalAlignment.Center;
            centerHitSurface.Background = new SolidColorBrush(
                MediaColor.FromArgb(1, 255, 255, 255));
            hitSurface.Children.Add(centerHitSurface);
            hitSurface.Children.Add(visual);
            Content = hitSurface;
            details = new DetailsWindow();
            details.SetEnabledAgents(settings.GetEnabledAgents());
            details.SizeChanged += delegate(object sender, SizeChangedEventArgs e)
            {
                if (e.HeightChanged && details.IsVisible) PositionDetails();
            };
            details.AgentSelected += delegate(AgentKind agent)
            {
                Dispatcher.BeginInvoke(new Action(delegate { SetFocusedAgent(agent); }));
            };
            monitor = new CodexSessionMonitor();
            claudeMonitor = new ClaudeHookStatusMonitor();
            claudeTranscriptMonitor = new ClaudeTranscriptSessionMonitor();
            grokMonitor = new GrokHookStatusMonitor();
            piMonitor = new PiStatusMonitor();
            piRuntimeMonitor = new PiRuntimeMonitor();
            monitor.Changed += delegate
            {
                if (!settings.Paused && settings.GetFocusedAgent() == AgentKind.Codex) RefreshState();
            };
            foregroundTimer = new DispatcherTimer(DispatcherPriority.Background);
            foregroundTimer.Interval = TimeSpan.FromMilliseconds(300);
            foregroundTimer.Tick += OnForegroundTick;
            hoverHideTimer = new DispatcherTimer();
            hoverHideTimer.Interval = TimeSpan.FromMilliseconds(220);
            hoverHideTimer.Tick += delegate
            {
                hoverHideTimer.Stop();
                if (!IsMouseOver && !details.IsMouseOver)
                {
                    details.Hide();
                }
            };
            string performanceLogPath = Environment.GetEnvironmentVariable(
                "AGENTHALO_PERF_LOG");
            if (!String.IsNullOrWhiteSpace(performanceLogPath))
            {
                performanceTimer = new DispatcherTimer(DispatcherPriority.Background);
                performanceTimer.Interval = TimeSpan.FromSeconds(5);
                performanceTimer.Tick += delegate
                {
                    File.WriteAllText(performanceLogPath,
                        DateTime.Now.ToString("o", CultureInfo.InvariantCulture) +
                        Environment.NewLine + visual.PerformanceSummary,
                        Encoding.UTF8);
                };
            }
            MouseEnter += delegate
            {
                hoverHideTimer.Stop();
                ShowHoverDetails();
            };
            MouseLeave += delegate
            {
                hoverHideTimer.Stop();
                hoverHideTimer.Start();
            };
            details.MouseEnter += delegate { hoverHideTimer.Stop(); };
            details.MouseLeave += delegate
            {
                hoverHideTimer.Stop();
                hoverHideTimer.Start();
            };

            MouseLeftButtonDown += OnMouseDown;
            MouseMove += OnMouseMove;
            MouseLeftButtonUp += OnMouseUp;
            MouseRightButtonUp += delegate
            {
                if (tray.ContextMenuStrip != null)
                {
                    tray.ContextMenuStrip.Show(Forms.Control.MousePosition);
                }
            };
            MouseDoubleClick += OnDoubleClick;
            SourceInitialized += OnSourceInitialized;
            Loaded += OnLoaded;
            Closing += OnClosing;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            tray = new Forms.NotifyIcon();
            tray.Text = "Agent Halo";
            tray.Icon = CreateTrayIcon(DrawingColor.FromArgb(43, 200, 255));
            tray.Visible = true;
            tray.DoubleClick += delegate
            {
                Dispatcher.BeginInvoke(new Action(ToggleDetails));
            };
            BuildTrayMenu();

            L10n.Instance.LanguageChanged += (s, ev) =>
            {
                Dispatcher.Invoke(new Action(BuildTrayMenu));
            };
        }

        public static bool IsValidScalePercent(int value)
        {
            return HaloScalePresets.Contains(value);
        }

        private static double SizeForScale(int percent)
        {
            return HaloSize * percent / 100.0;
        }

        public static double DiagnosticSizeForScale(int percent)
        {
            return SizeForScale(IsValidScalePercent(percent) ? percent : 100);
        }

        public static bool DiagnosticIsFrameVisible(
            System.Drawing.Rectangle frame,
            IEnumerable<System.Drawing.Rectangle> workingAreas)
        {
            return workingAreas.Any(delegate(System.Drawing.Rectangle area)
            {
                return area.IntersectsWith(frame);
            });
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // Single upgrade path: migrate data → stage stable hook binaries →
            // rewrite Claude/Grok hooks only when unhealthy.
            AgentHaloRuntimeBootstrap.Bootstrap();
            RestorePosition();
            RecoverHaloIfOffscreen();
            UpdateFocusedAgentMonitoring();
            ConfigureFocusedUsageProvider(settings.GetFocusedAgent());
            RefreshState();
            codexWasForeground = IsCodexForeground();
            foregroundTimer.Start();
            if (performanceTimer != null)
            {
                visual.ResetPerformanceMetrics();
                performanceTimer.Start();
            }
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                Dispatcher.BeginInvoke(new Action(RecoverHaloIfOffscreen));
            }
        }

        private void OnForegroundTick(object sender, EventArgs e)
        {
            if (settings.Paused)
            {
                return;
            }
            if (PollAttentionAutoSwitch()) return;
            AgentKind focusedAgent = settings.GetFocusedAgent();
            if (focusedAgent == AgentKind.ClaudeCode)
            {
                bool claudeChanged = claudeMonitor.Refresh();
                claudeChanged = claudeTranscriptMonitor.Refresh() || claudeChanged;
                if (claudeChanged || (aggregate != null &&
                    aggregate.State == HaloState.Done))
                {
                    RefreshState();
                }
                return;
            }
            if (focusedAgent == AgentKind.Grok)
            {
                bool grokChanged = grokMonitor.Refresh();
                bool grokPresent = GrokActiveSessionsReader.HasLiveSession(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                bool grokPresenceChanged = !lastGrokPresent.HasValue ||
                    lastGrokPresent.Value != grokPresent;
                lastGrokPresent = grokPresent;
                if (ShouldRefreshGrokStateForTick(
                    grokChanged, grokPresenceChanged, aggregate))
                {
                    RefreshState();
                }
                return;
            }
            if (focusedAgent == AgentKind.Pi)
            {
                bool piChanged = piMonitor.Refresh();
                bool piRuntimeChanged = piRuntimeMonitor.Refresh();
                bool piPresent = piMonitor.LiveSessionIds().Count > 0 ||
                    piRuntimeMonitor.IsRunning;
                bool piPresenceChanged = !lastPiPresent.HasValue ||
                    lastPiPresent.Value != piPresent;
                lastPiPresent = piPresent;
                if (piChanged || piRuntimeChanged || piPresenceChanged ||
                    (aggregate != null && aggregate.State == HaloState.Done))
                {
                    RefreshState();
                }
                return;
            }
            if (focusedAgent == AgentKind.OpenCode || focusedAgent == AgentKind.WorkBuddy ||
                focusedAgent == AgentKind.DeepSeek || focusedAgent == AgentKind.Antigravity)
            {
                RefreshState();
                return;
            }
            // Re-evaluate presence on every tick so offline becomes visible as
            // soon as the main Codex process exits — even if residual helpers
            // previously kept a false-positive "running" flag until later.
            bool codexRunning = CodexRuntimeReader.IsRunning();
            bool codexRunningChanged = !lastCodexRunning.HasValue ||
                lastCodexRunning.Value != codexRunning;
            lastCodexRunning = codexRunning;

            bool codexIsForeground = IsCodexForeground();
            if (settings.GetFocusedAgent() == AgentKind.Codex &&
                codexIsForeground && !codexWasForeground && !demoState.HasValue &&
                aggregate != null && aggregate.State == HaloState.Done)
            {
                AcknowledgeCompleted();
            }
            if (aggregate != null && aggregate.State == HaloState.Error)
            {
                if (codexIsForeground)
                {
                    errorPresentation = ErrorPresentation.Bright;
                }
                else if (codexWasForeground)
                {
                    errorPresentation = ErrorPresentation.Dim;
                    errorDimmedUtc = DateTime.UtcNow;
                }
            }
            // Keep refreshing while COMPLETE so the short done window can settle
            // to STANDBY without requiring a foreground or process edge.
            bool doneNeedsSettle = aggregate != null &&
                aggregate.State == HaloState.Done &&
                settings.GetFocusedAgent() == AgentKind.Codex;
            if (codexRunningChanged ||
                codexIsForeground != codexWasForeground ||
                errorPresentation == ErrorPresentation.Dim ||
                doneNeedsSettle)
            {
                RefreshState();
            }
            codexWasForeground = codexIsForeground;
        }

        private bool PollAttentionAutoSwitch()
        {
            if (!settings.AutoSwitchOnAttention || demoState.HasValue) return false;
            DateTime now = DateTime.UtcNow;
            if (now < nextAttentionPollUtc) return false;
            nextAttentionPollUtc = now.AddMilliseconds(1200);
            var enabled = new HashSet<AgentKind>(settings.GetEnabledAgents());
            AgentKind focused = settings.GetFocusedAgent();
            var states = new List<AggregateSnapshot>();
            if (aggregate != null && aggregate.FocusedAgent == focused) states.Add(aggregate);
            if (pendingHookAttention != null && pendingHookAttention.IsCompleted)
            {
                if (AttentionAutoSwitch.HasFreshResult(pendingHookAttention, hookAttentionStartedUtc, now))
                    states.AddRange(pendingHookAttention.Result.Where(s => s.FocusedAgent != focused));
                pendingHookAttention = null;
            }
            if (pendingHookAttention == null)
            {
                AgentKind[] hooks = enabled.Where(a => a != focused && BackgroundHookAttentionReader.CanRead(a)).ToArray();
                if (hooks.Length > 0)
                {
                    hookAttentionStartedUtc = now;
                    pendingHookAttention = Task.Run(() => backgroundHookAttention.Read(hooks));
                }
            }
            foreach (AgentKind agent in enabled)
            {
                if (agent == focused) continue;
                switch (agent)
                {
                    case AgentKind.Codex: states.Add(monitor.GetAggregate(settings)); break;
                    case AgentKind.OpenCode: states.Add(openCodeMonitor.ReadBackgroundAttention()); break;
                    case AgentKind.WorkBuddy: states.Add(workBuddyMonitor.ReadBackgroundAttention()); break;
                    case AgentKind.DeepSeek: states.Add(deepSeekMonitor.ReadBackgroundAttention()); break;
                    case AgentKind.Antigravity: states.Add(antigravityMonitor.ReadBackgroundAttention()); break;
                }
            }
            AgentKind? target = attentionAutoSwitch.Observe(states, enabled, focused);
            if (!target.HasValue) return false;
            SetFocusedAgent(target.Value);
            return true;
        }

        private static bool IsCodexForeground()
        {
            try
            {
                IntPtr handle = GetForegroundWindow();
                if (handle == IntPtr.Zero)
                {
                    return false;
                }
                uint processId;
                GetWindowThreadProcessId(handle, out processId);
                Process process = Process.GetProcessById((int)processId);
                return process.ProcessName.IndexOf("codex",
                           StringComparison.OrdinalIgnoreCase) >= 0 ||
                       process.MainWindowTitle.IndexOf("codex",
                           StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch
            {
                return false;
            }
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            int style = GetWindowLong(handle, -20);
            SetWindowLong(handle, -20, style | 0x08000000 | 0x00000080);
        }

        private void RestorePosition()
        {
            Rect area = GetWorkAreaDip();
            if (settings.HasPosition)
            {
                Left = Math.Max(area.Left - Width + 24, Math.Min(settings.Left, area.Right - 24));
                Top = Math.Max(area.Top - Height + 24, Math.Min(settings.Top, area.Bottom - 24));
            }
            else
            {
                Left = area.Right - Width - 28;
                Top = area.Top + 110;
            }
        }

        private void RefreshState()
        {
            if (settings.GetFocusedAgent() == AgentKind.ClaudeCode)
            {
                claudeMonitor.Refresh();
                claudeTranscriptMonitor.Refresh();
                HashSet<string> liveClaudeSessionIds =
                    ClaudeLiveSessionReader.LiveSessionIds();
                aggregate = GetClaudeAggregate(liveClaudeSessionIds);
                if (demoState.HasValue)
                {
                    aggregate.State = demoState.Value;
                    aggregate.Label = CodexSessionMonitor.StateLabel(demoState.Value);
                    aggregate.Detail = "Preview mode";
                }
                int claudeCount = aggregate.Sessions == null ? 0 : aggregate.Sessions.Count;
                // PAUSED must win over STANDBY (aggregate is Idle when paused).
                bool showClaudeStandby = !demoState.HasValue &&
                    !settings.Paused &&
                    aggregate.State == HaloState.Idle &&
                    liveClaudeSessionIds.Count > 0;
                visual.SetSteadyDone(showClaudeStandby);
                visual.SetErrorPresentation(demoErrorPresentation ?? ErrorPresentation.Flashing);
                visual.SetState(showClaudeStandby ? HaloState.Done : aggregate.State,
                    showClaudeStandby ? "STANDBY" : aggregate.Label, claudeCount);
                visual.SetAnswerStreaming(false);
                AggregateSnapshot claudeDisplayAggregate = aggregate;
                if (showClaudeStandby)
                {
                    claudeDisplayAggregate = new AggregateSnapshot
                    {
                        State = HaloState.Done,
                        Label = "STANDBY",
                        Detail = L10n.Instance["status.standby_claude"],
                        Sessions = aggregate.Sessions,
                        AnswerStreaming = false,
                        FocusedAgent = AgentKind.ClaudeCode
                    };
                }
                displayAggregate = claudeDisplayAggregate;
                tray.Text = ("Agent Halo · " + claudeDisplayAggregate.Label).Substring(0,
                    Math.Min(63, ("Agent Halo · " + claudeDisplayAggregate.Label).Length));
                details.UpdateContent(claudeDisplayAggregate, aggregate.Sessions);
                UpdateAgentMenuChecks();
                return;
            }

            if (settings.GetFocusedAgent() == AgentKind.Grok)
            {
                GrokUsageMonitor.Instance.RequestRefresh();
                grokMonitor.Refresh();
                List<GrokActiveSessionRef> liveGrokSessions =
                    GrokActiveSessionsReader.LiveSessions(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                bool grokPresent = liveGrokSessions.Count > 0;
                lastGrokPresent = grokPresent;
                aggregate = GetGrokAggregate(liveGrokSessions);
                if (demoState.HasValue)
                {
                    aggregate.State = demoState.Value;
                    aggregate.Label = CodexSessionMonitor.StateLabel(demoState.Value);
                    aggregate.Detail = "Preview mode";
                }
                int grokCount = aggregate.Sessions == null ? 0 : aggregate.Sessions.Count;
                // PAUSED must win over STANDBY (aggregate is Idle when paused).
                bool showGrokStandby = !demoState.HasValue &&
                    !settings.Paused &&
                    aggregate.State == HaloState.Idle &&
                    grokPresent;
                visual.SetSteadyDone(showGrokStandby);
                visual.SetErrorPresentation(demoErrorPresentation ?? ErrorPresentation.Flashing);
                visual.SetState(showGrokStandby ? HaloState.Done : aggregate.State,
                    showGrokStandby ? "STANDBY" : aggregate.Label, grokCount);
                visual.SetAnswerStreaming(false);
                AggregateSnapshot grokDisplayAggregate = aggregate;
                if (showGrokStandby)
                {
                    grokDisplayAggregate = new AggregateSnapshot
                    {
                        State = HaloState.Done,
                        Label = "STANDBY",
                        Detail = L10n.Instance["status.standby_grok"],
                        Sessions = aggregate.Sessions,
                        AnswerStreaming = false,
                        FocusedAgent = AgentKind.Grok
                    };
                }
                else if (!demoState.HasValue &&
                    aggregate.State == HaloState.Idle &&
                    (aggregate.Sessions == null || aggregate.Sessions.Count == 0))
                {
                    grokDisplayAggregate = new AggregateSnapshot
                    {
                        State = HaloState.Idle,
                        Label = aggregate.Label,
                        Detail = L10n.Instance["status.offline_grok"],
                        Sessions = aggregate.Sessions,
                        AnswerStreaming = false,
                        FocusedAgent = AgentKind.Grok
                    };
                }
                displayAggregate = grokDisplayAggregate;
                tray.Text = ("Agent Halo · " + grokDisplayAggregate.Label).Substring(0,
                    Math.Min(63, ("Agent Halo · " + grokDisplayAggregate.Label).Length));
                details.UpdateContent(grokDisplayAggregate, aggregate.Sessions);
                UpdateAgentMenuChecks();
                return;
            }

            if (settings.GetFocusedAgent() == AgentKind.Pi)
            {
                piMonitor.Refresh();
                piRuntimeMonitor.Refresh();
                HashSet<string> livePiSessionIds = piMonitor.LiveSessionIds();
                bool piPresent = livePiSessionIds.Count > 0 ||
                    piRuntimeMonitor.IsRunning;
                lastPiPresent = piPresent;
                List<SessionSnapshot> piSnapshots = piMonitor.Snapshots();
                SessionSnapshot runtimeSnapshot = piRuntimeMonitor.Snapshot();
                MergePiRuntimeSnapshot(piSnapshots, runtimeSnapshot);
                aggregate = BuildPiAggregateForTest(piSnapshots,
                    settings.Paused, livePiSessionIds, piPresent, DateTime.UtcNow);
                if (demoState.HasValue)
                {
                    aggregate.State = demoState.Value;
                    aggregate.Label = CodexSessionMonitor.StateLabel(demoState.Value);
                    aggregate.Detail = "Preview mode";
                }
                int piCount = aggregate.Sessions == null ? 0 : aggregate.Sessions.Count;
                bool showPiStandby = !demoState.HasValue && !settings.Paused &&
                    aggregate.State == HaloState.Idle && piPresent;
                visual.SetSteadyDone(showPiStandby);
                visual.SetErrorPresentation(demoErrorPresentation ??
                    ErrorPresentation.Flashing);
                visual.SetState(showPiStandby ? HaloState.Done : aggregate.State,
                    showPiStandby ? "STANDBY" : aggregate.Label, piCount);
                visual.SetAnswerStreaming(false);
                AggregateSnapshot piDisplayAggregate = aggregate;
                if (showPiStandby)
                {
                    piDisplayAggregate = new AggregateSnapshot
                    {
                        State = HaloState.Done,
                        Label = "STANDBY",
                        Detail = L10n.Instance["status.standby_pi"],
                        Sessions = aggregate.Sessions,
                        AnswerStreaming = false,
                        FocusedAgent = AgentKind.Pi
                    };
                }
                else if (!demoState.HasValue && aggregate.State == HaloState.Idle)
                {
                    piDisplayAggregate = new AggregateSnapshot
                    {
                        State = HaloState.Idle,
                        Label = aggregate.Label,
                        Detail = L10n.Instance["status.offline_pi"],
                        Sessions = aggregate.Sessions,
                        AnswerStreaming = false,
                        FocusedAgent = AgentKind.Pi
                    };
                }
                displayAggregate = piDisplayAggregate;
                tray.Text = ("Agent Halo · " + piDisplayAggregate.Label).Substring(0,
                    Math.Min(63, ("Agent Halo · " + piDisplayAggregate.Label).Length));
                details.UpdateContent(piDisplayAggregate, aggregate.Sessions);
                UpdateAgentMenuChecks();
                return;
            }

            AgentKind localAgent = settings.GetFocusedAgent();
            if (localAgent == AgentKind.OpenCode || localAgent == AgentKind.WorkBuddy ||
                localAgent == AgentKind.DeepSeek || localAgent == AgentKind.Antigravity)
            {
                if (localAgent == AgentKind.Antigravity) aggregate = antigravityMonitor.Aggregate(settings.Paused);
                else if (localAgent == AgentKind.DeepSeek) aggregate = deepSeekMonitor.Aggregate(settings.Paused);
                else if (localAgent == AgentKind.WorkBuddy) aggregate = workBuddyMonitor.Aggregate(settings.Paused);
                else aggregate = openCodeMonitor.Aggregate(settings.Paused);
                if (demoState.HasValue)
                {
                    aggregate.State = demoState.Value;
                    aggregate.Label = CodexSessionMonitor.StateLabel(demoState.Value);
                    aggregate.Detail = "Preview mode";
                }
                visual.SetSteadyDone(aggregate.Label == "STANDBY");
                visual.SetErrorPresentation(demoErrorPresentation ?? ErrorPresentation.Flashing);
                visual.SetState(aggregate.State, aggregate.Label, aggregate.Sessions.Count);
                visual.SetAnswerStreaming(false);
                displayAggregate = aggregate;
                tray.Text = "Agent Halo · " + aggregate.Label;
                details.UpdateContent(aggregate, aggregate.Sessions);
                UpdateAgentMenuChecks();
                return;
            }
            aggregate = monitor.GetAggregate(settings);
            bool codexRunning = CodexRuntimeReader.IsRunning();
            string appFailure;
            DateTime appFailureUtc;
            if (codexRunning && aggregate.Presence == AgentPresenceState.Standby &&
                CodexFailureReader.TryReadRecent(out appFailure, out appFailureUtc) &&
                appFailureUtc > settings.GetAcknowledgedErrorUtc())
            {
                aggregate.State = HaloState.Error;
                aggregate.Label = CodexSessionMonitor.StateLabel(HaloState.Error);
                aggregate.Detail = appFailure;
                aggregate.TurnPhase = AgentTurnPhase.Failed;
                aggregate.Activity = AgentActivityKind.None;
                aggregate.EvidenceSource = AgentEvidenceSource.DiagnosticSqlite;
                aggregate.EvidenceKind = "application_failure";
                aggregate.AttentionReason = AgentAttentionReason.None;
                aggregate.FailureSeverity = AgentFailureSeverity.TransientApplication;
                aggregate.Sessions.Add(new SessionSnapshot
                {
                    ThreadId = "codex-app",
                    ProjectName = "Codex",
                    Agent = AgentKind.Codex,
                    State = HaloState.Error,
                    Action = appFailure,
                    LastEventUtc = appFailureUtc,
                    Active = false,
                    TurnPhase = AgentTurnPhase.Failed,
                    Activity = AgentActivityKind.None,
                    EvidenceSource = AgentEvidenceSource.DiagnosticSqlite,
                    EvidenceKind = "application_failure",
                    FailureSeverity = AgentFailureSeverity.TransientApplication
                });
            }
            if (aggregate.State == HaloState.Error)
            {
                DateTime previousErrorUtc = activeErrorUtc;
                SessionSnapshot latestError = aggregate.Sessions
                    .Where(delegate(SessionSnapshot session)
                    {
                        return session.State == HaloState.Error;
                    })
                    .OrderByDescending(delegate(SessionSnapshot session)
                    {
                        return session.LastEventUtc;
                    }).FirstOrDefault();
                activeErrorUtc = latestError == null ? DateTime.UtcNow : latestError.LastEventUtc;
                if (activeErrorUtc <= settings.GetAcknowledgedErrorUtc())
                {
                    SetCodexIdlePresentation(aggregate, codexRunning);
                }
                else if (activeErrorUtc > previousErrorUtc)
                {
                    errorPresentation = IsCodexForeground()
                        ? ErrorPresentation.Bright : ErrorPresentation.Flashing;
                }
                else if (IsCodexForeground())
                {
                    errorPresentation = ErrorPresentation.Bright;
                }
                else if (errorPresentation != ErrorPresentation.Dim)
                {
                    errorPresentation = ErrorPresentation.Flashing;
                }
            }
            if (errorPresentation == ErrorPresentation.Dim &&
                DateTime.UtcNow - errorDimmedUtc >= TimeSpan.FromMinutes(1))
            {
                settings.AcknowledgedErrorAt = activeErrorUtc.ToString("o");
                SettingsStorage.Save(settings);
                errorPresentation = ErrorPresentation.Flashing;
                SetCodexIdlePresentation(aggregate, codexRunning);
            }
            if (demoState.HasValue)
            {
                aggregate.State = demoState.Value;
                aggregate.Label = CodexSessionMonitor.StateLabel(demoState.Value);
                aggregate.Detail = "Preview mode";
                aggregate.Presence = AgentPresenceState.Active;
            }
            int count = aggregate.Sessions == null ? 0 : aggregate.Sessions.Count;
            bool showGreenStandby = !demoState.HasValue &&
                aggregate.Presence == AgentPresenceState.Standby &&
                aggregate.TurnPhase == AgentTurnPhase.None &&
                String.Equals(aggregate.Label, "STANDBY",
                    StringComparison.OrdinalIgnoreCase);
            visual.SetSteadyDone(showGreenStandby);
            visual.SetErrorPresentation(demoErrorPresentation ?? errorPresentation);
            visual.SetState(aggregate.State, aggregate.Label, count);
            visual.SetAnswerStreaming(false);
            AggregateSnapshot codexDisplayAggregate = aggregate;
            displayAggregate = codexDisplayAggregate;
            tray.Text = ("Agent Halo · " + codexDisplayAggregate.Label).Substring(0,
                Math.Min(63, ("Agent Halo · " + codexDisplayAggregate.Label).Length));
            details.UpdateContent(codexDisplayAggregate, monitor.GetAllRecent());
            UpdateAgentMenuChecks();
        }

        private static void SetCodexIdlePresentation(AggregateSnapshot snapshot,
            bool codexRunning)
        {
            snapshot.TurnPhase = AgentTurnPhase.None;
            snapshot.Activity = AgentActivityKind.None;
            snapshot.EvidenceSource = AgentEvidenceSource.Process;
            snapshot.EvidenceKind = codexRunning
                ? "process_running" : "process_stopped";
            snapshot.AttentionReason = AgentAttentionReason.None;
            snapshot.FailureSeverity = AgentFailureSeverity.None;
            if (codexRunning)
            {
                snapshot.State = HaloState.Done;
                snapshot.Label = "STANDBY";
                snapshot.Detail = L10n.Instance["status.standby_codex"];
                snapshot.Presence = AgentPresenceState.Standby;
            }
            else
            {
                snapshot.State = HaloState.Idle;
                snapshot.Label = CodexSessionMonitor.StateLabel(HaloState.Idle);
                snapshot.Detail = L10n.Instance["status.offline_codex"];
                snapshot.Presence = AgentPresenceState.Offline;
            }
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }
            dragStart = GetCursorDip();
            windowStart = new MediaPoint(Left, Top);
            dragging = true;
            moved = false;
            CaptureMouse();
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!dragging || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }
            MediaPoint current = GetCursorDip();
            double dx = current.X - dragStart.X;
            double dy = current.Y - dragStart.Y;
            if (Math.Abs(dx) + Math.Abs(dy) > 4)
            {
                moved = true;
            }
            Left = windowStart.X + dx;
            Top = windowStart.Y + dy;
            if (details.IsVisible)
            {
                PositionDetails();
            }
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!dragging)
            {
                return;
            }
            dragging = false;
            ReleaseMouseCapture();
            if (moved)
            {
                SnapToEdges();
                SavePosition();
            }
        }

        private void OnDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ActivateFocusedAgent();
            e.Handled = true;
        }

        private void ActivateFocusedAgent()
        {
            if (settings.GetFocusedAgent() == AgentKind.Antigravity)
            {
                int pid = antigravityMonitor.HostPid();
                if (!settings.Paused && pid > 0) ActivateHostProcess(pid);
                return;
            }
            if (settings.GetFocusedAgent() == AgentKind.DeepSeek)
            {
                int pid = deepSeekMonitor.HostPid();
                if (!settings.Paused && pid > 0) ActivateHostProcess(pid);
                return;
            }
            if (settings.GetFocusedAgent() == AgentKind.WorkBuddy)
            {
                int pid = workBuddyMonitor.HostPid();
                if (!settings.Paused && pid > 0) ActivateHostProcess(pid);
                return;
            }
            if (settings.GetFocusedAgent() == AgentKind.OpenCode)
            {
                if (!settings.Paused)
                {
                    openCodeMonitor.Refresh();
                    int host = ProcessTreeHostWalker.ResolveHost(openCodeMonitor.HostPid(),
                        HostProcessTable.Live(), Process.GetCurrentProcess().Id);
                    if (host > 0) ActivateHostProcess(host);
                }
                return;
            }
            AgentKind focused = settings.GetFocusedAgent();
            if (focused == AgentKind.Codex)
            {
                BringCodexForward();
                return;
            }
            FocusedAgentActivator.Activate(
                focused,
                aggregate != null && aggregate.Sessions != null
                    ? aggregate.Sessions
                    : new List<SessionSnapshot>(),
                HookSnapshots(focused),
                settings.Paused,
                CollectLiveEvidence(focused),
                HostProcessTable.Live(),
                Process.GetCurrentProcess().Id,
                BringCodexForward,
                ActivateHostProcess);
        }

        private IList<SessionSnapshot> HookSnapshots(AgentKind focused)
        {
            if (focused == AgentKind.ClaudeCode)
            {
                return ClaudeStatusSourceMerger.Merge(
                    claudeMonitor.Snapshots(), claudeTranscriptMonitor.Snapshots());
            }
            if (focused == AgentKind.Grok)
            {
                return grokMonitor.Snapshots();
            }
            if (focused == AgentKind.Pi)
            {
                return piMonitor.Snapshots();
            }
            return new List<SessionSnapshot>();
        }

        private FocusedSessionLiveEvidence CollectLiveEvidence(AgentKind focused)
        {
            FocusedSessionLiveEvidence evidence = new FocusedSessionLiveEvidence();
            if (focused == AgentKind.ClaudeCode)
            {
                evidence.Claude = ClaudeLiveSessionReader.LiveSessions();
            }
            else if (focused == AgentKind.Grok)
            {
                evidence.Grok = GrokActiveSessionsReader.LiveSessions(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            }
            else if (focused == AgentKind.Pi)
            {
                evidence.Pi = MergePiLivePidsForTest(
                    piMonitor.LivePids(),
                    piRuntimeMonitor.ProcessId,
                    piRuntimeMonitor.Snapshot());
            }
            return evidence;
        }

        internal static List<PiLivePid> MergePiLivePidsForTest(
            IList<PiLivePid> statusPids, int runtimePid, SessionSnapshot runtimeSession)
        {
            List<PiLivePid> result = statusPids == null
                ? new List<PiLivePid>()
                : statusPids.Where(delegate(PiLivePid item)
                {
                    return item != null;
                }).ToList();
            if (runtimePid <= 0 || runtimeSession == null ||
                String.IsNullOrEmpty(runtimeSession.ThreadId) ||
                result.Any(delegate(PiLivePid item)
                {
                    return String.Equals(item.SessionId, runtimeSession.ThreadId,
                        StringComparison.OrdinalIgnoreCase);
                }))
            {
                return result;
            }
            result.Add(new PiLivePid
            {
                SessionId = runtimeSession.ThreadId,
                ProcessId = runtimePid
            });
            return result;
        }

        private void ActivateHostProcess(int processId)
        {
            try
            {
                IntPtr windowHandle = IntPtr.Zero;
                using (Process process = Process.GetProcessById(processId))
                {
                    windowHandle = process.MainWindowHandle;
                }
                if (windowHandle == IntPtr.Zero)
                {
                    windowHandle = FindTopLevelWindowForProcess(processId);
                }
                if (windowHandle != IntPtr.Zero)
                {
                    ShowWindow(windowHandle, 9);
                    SetForegroundWindow(windowHandle);
                }
            }
            catch (Exception ex)
            {
                SettingsStorage.Log("Bring session host forward failed: " + ex.Message);
            }
        }

        private static IntPtr FindTopLevelWindowForProcess(int processId)
        {
            IntPtr result = IntPtr.Zero;
            EnumWindows(delegate(IntPtr candidate, IntPtr parameter)
            {
                uint ownerProcessId;
                GetWindowThreadProcessId(candidate, out ownerProcessId);
                if (ownerProcessId == (uint)processId && IsWindowVisible(candidate))
                {
                    result = candidate;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return result;
        }

        private void ToggleDetails()
        {
            if (details.IsVisible)
            {
                details.Hide();
            }
            else
            {
                ShowOrRefreshDetails(true);
            }
        }

        private void ShowHoverDetails()
        {
            ShowOrRefreshDetails(false);
        }

        private void ShowOrRefreshDetails(bool activate)
        {
            AggregateSnapshot detailsAggregate = displayAggregate ?? aggregate;
            if (detailsAggregate == null)
            {
                return;
            }
            if (details.Topmost != Topmost)
            {
                details.Topmost = Topmost;
            }
            details.UpdateContent(detailsAggregate, DetailsSessions(detailsAggregate));
            PositionDetails();
            if (!details.IsVisible)
            {
                details.Show();
                details.UpdateLayout();
            }
            PositionDetails();
            QueueDetailsReposition();
        }

        private void QueueDetailsReposition()
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                new Action(PositionDetails));
            Dispatcher.BeginInvoke(DispatcherPriority.Render,
                new Action(PositionDetails));
        }

        private List<SessionSnapshot> DetailsSessions(AggregateSnapshot detailsAggregate)
        {
            AgentKind focused = settings.GetFocusedAgent();
            if (focused == AgentKind.ClaudeCode || focused == AgentKind.Grok ||
                focused == AgentKind.Pi || focused == AgentKind.OpenCode || focused == AgentKind.WorkBuddy ||
                focused == AgentKind.DeepSeek || focused == AgentKind.Antigravity)
            {
                return detailsAggregate == null || detailsAggregate.Sessions == null
                    ? new List<SessionSnapshot>() : detailsAggregate.Sessions;
            }
            return monitor.GetAllRecent();
        }

        private void PositionDetails()
        {
            Rect area = GetWorkAreaDip();
            double gap = 10;
            double proposedLeft = Left - details.Width - gap;
            if (proposedLeft < area.Left + 8)
            {
                proposedLeft = Left + Width + gap;
            }
            double detailHeight = GetDetailsHeightForPosition();
            details.Left = Math.Max(area.Left + 8,
                Math.Min(proposedLeft, area.Right - details.Width - 8));
            details.Top = Math.Max(area.Top + 8,
                Math.Min(Top + Height / 2 - detailHeight / 2,
                    area.Bottom - Math.Max(detailHeight, 230) - 8));
        }

        private double GetDetailsHeightForPosition()
        {
            if (details.ActualHeight > 0)
            {
                return details.ActualHeight;
            }
            if (details.DesiredSize.Height > 0)
            {
                return details.DesiredSize.Height;
            }
            if (!Double.IsNaN(details.Height) && details.Height > 0)
            {
                return details.Height;
            }
            return 230;
        }

        private void SnapToEdges()
        {
            Rect area = GetWorkAreaDip();
            const double threshold = 26;
            if (Math.Abs(Left - area.Left) < threshold)
            {
                Left = area.Left + 8;
            }
            if (Math.Abs((Left + Width) - area.Right) < threshold)
            {
                Left = area.Right - Width - 8;
            }
            if (Math.Abs(Top - area.Top) < threshold)
            {
                Top = area.Top + 8;
            }
            if (Math.Abs((Top + Height) - area.Bottom) < threshold)
            {
                Top = area.Bottom - Height - 8;
            }
        }

        private MediaPoint GetCursorDip()
        {
            System.Drawing.Point cursor = Forms.Control.MousePosition;
            PresentationSource source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                System.Windows.Media.Matrix fromDevice =
                    source.CompositionTarget.TransformFromDevice;
                return fromDevice.Transform(new MediaPoint(cursor.X, cursor.Y));
            }
            return new MediaPoint(cursor.X, cursor.Y);
        }

        private Rect GetWorkAreaDip()
        {
            PresentationSource source = PresentationSource.FromVisual(this);
            if (source == null || source.CompositionTarget == null)
            {
                return SystemParameters.WorkArea;
            }

            System.Windows.Media.Matrix toDevice =
                source.CompositionTarget.TransformToDevice;
            System.Windows.Media.Matrix fromDevice =
                source.CompositionTarget.TransformFromDevice;
            MediaPoint centerDip = new MediaPoint(
                Double.IsNaN(Left) ? SystemParameters.WorkArea.Right - 60 : Left + Width / 2,
                Double.IsNaN(Top) ? SystemParameters.WorkArea.Top + 160 : Top + Height / 2);
            MediaPoint centerDevice = toDevice.Transform(centerDip);
            Forms.Screen screen = Forms.Screen.FromPoint(new System.Drawing.Point(
                (int)Math.Round(centerDevice.X), (int)Math.Round(centerDevice.Y)));
            System.Drawing.Rectangle work = screen.WorkingArea;
            MediaPoint topLeft = fromDevice.Transform(new MediaPoint(work.Left, work.Top));
            MediaPoint bottomRight = fromDevice.Transform(new MediaPoint(work.Right, work.Bottom));
            return new Rect(topLeft, bottomRight);
        }

        private Rect GetPrimaryWorkAreaDip()
        {
            Forms.Screen primary = Forms.Screen.PrimaryScreen;
            if (primary == null)
            {
                return SystemParameters.WorkArea;
            }
            PresentationSource source = PresentationSource.FromVisual(this);
            if (source == null || source.CompositionTarget == null)
            {
                return SystemParameters.WorkArea;
            }
            System.Windows.Media.Matrix fromDevice =
                source.CompositionTarget.TransformFromDevice;
            System.Drawing.Rectangle work = primary.WorkingArea;
            MediaPoint topLeft = fromDevice.Transform(
                new MediaPoint(work.Left, work.Top));
            MediaPoint bottomRight = fromDevice.Transform(
                new MediaPoint(work.Right, work.Bottom));
            return new Rect(topLeft, bottomRight);
        }

        private void EscapeOffscreen()
        {
            MoveHaloToPrimaryScreen();
            Topmost = settings.AlwaysOnTop;
            Activate();
        }

        private void MoveHaloToPrimaryScreen()
        {
            Rect area = GetPrimaryWorkAreaDip();
            Left = area.Right - Width - 28;
            Top = area.Top + 28;
            SavePosition();
        }

        private void RecoverHaloIfOffscreen()
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            NativeRect nativeFrame;
            if (handle == IntPtr.Zero || !GetWindowRect(handle, out nativeFrame))
            {
                return;
            }
            System.Drawing.Rectangle frame = System.Drawing.Rectangle.FromLTRB(
                nativeFrame.Left, nativeFrame.Top, nativeFrame.Right, nativeFrame.Bottom);
            IEnumerable<System.Drawing.Rectangle> areas = Forms.Screen.AllScreens
                .Select(delegate(Forms.Screen screen) { return screen.WorkingArea; });
            if (!DiagnosticIsFrameVisible(frame, areas))
            {
                MoveHaloToPrimaryScreen();
            }
        }

        private void SavePosition()
        {
            settings.HasPosition = true;
            settings.Left = Left;
            settings.Top = Top;
            SettingsStorage.Save(settings);
        }

        private void ApplyHaloScale(int percent)
        {
            if (!IsValidScalePercent(percent))
            {
                percent = 100;
            }
            double centerX = Double.IsNaN(Left) ? 0 : Left + Width / 2;
            double centerY = Double.IsNaN(Top) ? 0 : Top + Height / 2;
            double size = SizeForScale(percent);
            Width = size;
            Height = size;
            if (!Double.IsNaN(Left) && !Double.IsNaN(Top))
            {
                Left = centerX - size / 2;
                Top = centerY - size / 2;
                Rect area = GetWorkAreaDip();
                Left = Math.Max(area.Left + 8,
                    Math.Min(Left, area.Right - Width - 8));
                Top = Math.Max(area.Top + 8,
                    Math.Min(Top, area.Bottom - Height - 8));
            }
            settings.HaloScalePercent = percent;
            SavePosition();
            PositionDetails();
        }

        private void AcknowledgeCompleted()
        {
            if (aggregate == null || aggregate.Sessions == null)
            {
                return;
            }
            foreach (SessionSnapshot session in aggregate.Sessions)
            {
                if (session.State == HaloState.Done)
                {
                    settings.Acknowledge(session.ThreadId, session.CompletedUtc);
                }
            }
            SettingsStorage.Save(settings);
            RefreshState();
        }

        private AggregateSnapshot GetClaudeAggregate(ISet<string> liveSessionIds)
        {
            return BuildClaudeAggregate(ClaudeStatusSourceMerger.Merge(claudeMonitor.Snapshots(),
                claudeTranscriptMonitor.Snapshots()), liveSessionIds, settings.Paused, DateTime.UtcNow);
        }

        internal static AggregateSnapshot BuildClaudeAggregate(List<SessionSnapshot> merged,
            ISet<string> liveSessionIds, bool paused, DateTime now)
        {
            List<SessionSnapshot> sessions = merged
                .Where(delegate(SessionSnapshot snapshot)
                {
                    return IsHookActivitySessionVisible(
                        snapshot,
                        now,
                        IsHookSessionLive(snapshot, liveSessionIds));
                })
                .OrderBy(delegate(SessionSnapshot snapshot)
                {
                    return CodexSessionMonitor.StatePriority(snapshot.State);
                })
                .ThenByDescending(delegate(SessionSnapshot snapshot)
                {
                    return snapshot.LastEventUtc;
                })
                .ToList();

            AggregateSnapshot result = new AggregateSnapshot();
            result.FocusedAgent = AgentKind.ClaudeCode;
            result.Sessions = sessions;
            if (paused)
            {
                result.State = HaloState.Idle;
                result.Label = "PAUSED";
                result.Detail = "Monitoring paused";
                return result;
            }
            if (sessions.Count == 0)
            {
                result.State = HaloState.Idle;
                result.Label = CodexSessionMonitor.StateLabel(HaloState.Idle);
                result.Detail = "Claude Code is not running";
                return result;
            }
            SessionSnapshot primary = sessions[0];
            result.State = primary.State;
            result.Label = CodexSessionMonitor.StateLabel(primary.State);
            result.Detail = sessions.Count == 1
                ? primary.ProjectName + " · " + primary.Action
                : primary.ProjectName + " +" +
                    (sessions.Count - 1).ToString(CultureInfo.InvariantCulture);
            return result;
        }

        private AggregateSnapshot GetGrokAggregate(
            IList<GrokActiveSessionRef> liveSessions)
        {
            return BuildGrokAggregateForTest(
                grokMonitor.Snapshots(),
                settings.Paused,
                liveSessions,
                grokMonitor.TurnStates(),
                DateTime.UtcNow);
        }

        internal static AggregateSnapshot BuildPiAggregateForTest(
            IList<SessionSnapshot> allSessions,
            bool paused,
            ISet<string> liveSessionIds,
            DateTime now)
        {
            bool present = liveSessionIds != null && liveSessionIds.Count > 0;
            return BuildPiAggregateForTest(allSessions, paused, liveSessionIds,
                present, now);
        }

        internal static void MergePiRuntimeSnapshot(
            List<SessionSnapshot> snapshots, SessionSnapshot runtimeSnapshot)
        {
            if (snapshots == null || runtimeSnapshot == null)
            {
                return;
            }
            SessionSnapshot matching = snapshots.FirstOrDefault(
                delegate(SessionSnapshot item)
                {
                    return item != null && String.Equals(item.ThreadId,
                        runtimeSnapshot.ThreadId, StringComparison.OrdinalIgnoreCase);
                });
            if (matching == null)
            {
                snapshots.Add(runtimeSnapshot);
                return;
            }

            if (!String.IsNullOrWhiteSpace(runtimeSnapshot.ProjectName))
            {
                matching.ProjectName = runtimeSnapshot.ProjectName;
            }
            if (!String.IsNullOrWhiteSpace(runtimeSnapshot.WorkingDirectory))
            {
                matching.WorkingDirectory = runtimeSnapshot.WorkingDirectory;
            }
            if (!String.IsNullOrWhiteSpace(runtimeSnapshot.ModelName))
            {
                matching.ModelName = runtimeSnapshot.ModelName;
            }
            if (!String.IsNullOrWhiteSpace(runtimeSnapshot.ModelProvider))
            {
                matching.ModelProvider = runtimeSnapshot.ModelProvider;
            }
            matching.TurnInputTokens = runtimeSnapshot.TurnInputTokens;
            matching.TurnCachedInputTokens = runtimeSnapshot.TurnCachedInputTokens;
            matching.TurnOutputTokens = runtimeSnapshot.TurnOutputTokens;
            if (runtimeSnapshot.ContextWindowTokens > 0)
            {
                matching.ContextInputTokens = runtimeSnapshot.ContextInputTokens;
                matching.ContextWindowTokens = runtimeSnapshot.ContextWindowTokens;
            }

            // Keep authoritative hook activity while it is live. Once that
            // record has settled, the runtime session becomes the current idle
            // evidence; otherwise an old Done row hides a resumed Pi session.
            bool activeHook = matching.Active &&
                matching.State != HaloState.Idle &&
                matching.State != HaloState.Done;
            if (!activeHook)
            {
                matching.State = runtimeSnapshot.State;
                matching.Action = runtimeSnapshot.Action;
                matching.LastEventUtc = runtimeSnapshot.LastEventUtc;
                matching.CompletedUtc = DateTime.MinValue;
                matching.Active = runtimeSnapshot.Active;
                matching.TurnPhase = runtimeSnapshot.TurnPhase;
                matching.Activity = runtimeSnapshot.Activity;
                matching.EvidenceSource = runtimeSnapshot.EvidenceSource;
                matching.EvidenceKind = runtimeSnapshot.EvidenceKind;
            }
        }

        internal static AggregateSnapshot BuildPiAggregateForTest(
            IList<SessionSnapshot> allSessions,
            bool paused,
            ISet<string> liveSessionIds,
            bool present,
            DateTime now)
        {
            List<SessionSnapshot> source = allSessions == null
                ? new List<SessionSnapshot>()
                : allSessions.Where(delegate(SessionSnapshot snapshot)
                {
                    return snapshot != null && snapshot.Agent == AgentKind.Pi;
                }).ToList();
            List<SessionSnapshot> sessions = source.Where(delegate(SessionSnapshot snapshot)
            {
                bool live = liveSessionIds != null &&
                    liveSessionIds.Contains(snapshot.ThreadId);
                return IsHookActivitySessionVisible(snapshot, now, live);
            }).OrderBy(delegate(SessionSnapshot snapshot)
            {
                return CodexSessionMonitor.StatePriority(snapshot.State);
            }).ThenByDescending(delegate(SessionSnapshot snapshot)
            {
                return snapshot.LastEventUtc;
            }).ToList();
            AggregateSnapshot result = new AggregateSnapshot
            {
                FocusedAgent = AgentKind.Pi,
                Sessions = sessions
            };
            if (paused)
            {
                result.State = HaloState.Idle;
                result.Label = "PAUSED";
                result.Detail = "Monitoring paused";
            }
            else if (sessions.Count == 0)
            {
                // Keep the newest live idle snapshot for the details panel so
                // project/model/token/context do not disappear in STANDBY.
                if (present)
                {
                    result.Sessions = source.Where(delegate(SessionSnapshot snapshot)
                    {
                        return (liveSessionIds != null &&
                                liveSessionIds.Contains(snapshot.ThreadId)) ||
                            String.Equals(snapshot.EvidenceKind, "runtime-session",
                                StringComparison.OrdinalIgnoreCase);
                    }).OrderByDescending(delegate(SessionSnapshot snapshot)
                    {
                        return snapshot.LastEventUtc;
                    }).Take(1).ToList();
                }
                result.State = HaloState.Idle;
                result.Label = CodexSessionMonitor.StateLabel(HaloState.Idle);
                result.Detail = present
                    ? L10n.Instance["status.standby_pi"]
                    : L10n.Instance["status.offline_pi"];
            }
            else
            {
                SessionSnapshot primary = sessions[0];
                result.State = primary.State;
                result.Label = CodexSessionMonitor.StateLabel(primary.State);
                result.Detail = sessions.Count == 1
                    ? primary.ProjectName + " · " + primary.Action
                    : primary.ProjectName + " +" +
                        (sessions.Count - 1).ToString(CultureInfo.InvariantCulture);
            }
            return result;
        }

        internal static bool ShouldRefreshGrokStateForTick(
            bool monitorChanged,
            bool presenceChanged,
            AggregateSnapshot current)
        {
            return monitorChanged || presenceChanged ||
                (current != null && current.State == HaloState.Done);
        }

        internal static bool ShouldPollGrokUsageForAgent(AgentKind agent)
        {
            return agent == AgentKind.Grok;
        }

        internal static bool ShouldPollCodexUsageForAgent(AgentKind agent)
        {
            return agent == AgentKind.Codex;
        }

        private static void ConfigureFocusedUsageProvider(AgentKind agent)
        {
            UsageFocusGate.Activate(agent);
            CodexUsageMonitor.Instance.SetActive(
                ShouldPollCodexUsageForAgent(agent));
            GrokUsageMonitor.Instance.SetActive(
                ShouldPollGrokUsageForAgent(agent));
        }

        private static void SuspendFocusedUsageProviders()
        {
            UsageFocusGate.DeactivateAll();
            CodexUsageMonitor.Instance.SetActive(false);
            GrokUsageMonitor.Instance.SetActive(false);
        }

        /// <summary>
        /// Visibility for Claude/Grok hook-driven sessions in the focus aggregate.
        /// Attention (NEEDS YOU) is kept without a lastEvent age cutoff so long
        /// human approval waits do not fall through to STANDBY.
        /// </summary>
        internal static bool IsHookActivitySessionVisible(
            SessionSnapshot snapshot, DateTime now, bool sessionLive)
        {
            if (snapshot == null)
            {
                return false;
            }
            if (snapshot.State == HaloState.Done)
            {
                return snapshot.CompletedUtc >= now.AddSeconds(-8);
            }
            if (snapshot.State == HaloState.Attention)
            {
                return sessionLive && snapshot.Active;
            }
            if (snapshot.State == HaloState.Error)
            {
                return snapshot.LastEventUtc >= now.AddHours(-1);
            }
            if (snapshot.Agent == AgentKind.Pi)
            {
                // Pi emits state boundaries rather than every streamed token. Long tools/thinking
                // remain active until their next lifecycle event or the current process exits.
                return sessionLive && snapshot.Active;
            }
            return sessionLive && snapshot.Active &&
                snapshot.LastEventUtc >= now.AddMinutes(-10);
        }

        internal static bool IsHookSessionLive(
            SessionSnapshot snapshot, ISet<string> liveSessionIds)
        {
            if (snapshot == null || liveSessionIds == null ||
                liveSessionIds.Count == 0)
            {
                return false;
            }
            if (liveSessionIds.Contains(snapshot.ThreadId))
            {
                return true;
            }
            return (snapshot.Agent == AgentKind.Grok &&
                    String.Equals(snapshot.ThreadId, "grok",
                        StringComparison.OrdinalIgnoreCase)) ||
                (snapshot.Agent == AgentKind.ClaudeCode &&
                    String.Equals(snapshot.ThreadId, "claude-code",
                        StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsGrokHookSessionLive(
            SessionSnapshot snapshot,
            IList<GrokActiveSessionRef> liveSessions,
            IDictionary<string, GrokSessionTurnState> turnStates,
            DateTime now)
        {
            if (snapshot == null || liveSessions == null || liveSessions.Count == 0)
            {
                return false;
            }

            GrokSessionTurnState turnState = null;
            if (turnStates != null && !String.IsNullOrEmpty(snapshot.ThreadId))
            {
                turnStates.TryGetValue(snapshot.ThreadId, out turnState);
            }
            // A newer durable turn end wins over a stale registry entry.
            if (turnState != null && !turnState.IsOpen &&
                turnState.LastEndedAtUtc != DateTime.MinValue &&
                turnState.LastEndedAtUtc >= snapshot.LastEventUtc)
            {
                return false;
            }

            if (liveSessions.Any(delegate(GrokActiveSessionRef session)
                {
                    return session != null && String.Equals(session.SessionId,
                        snapshot.ThreadId, StringComparison.OrdinalIgnoreCase);
                }) || (String.Equals(snapshot.ThreadId, "grok",
                    StringComparison.OrdinalIgnoreCase) && liveSessions.Count > 0))
            {
                return true;
            }

            string snapshotDirectory = NormalizeDirectory(snapshot.WorkingDirectory);
            if (String.IsNullOrEmpty(snapshotDirectory))
            {
                return false;
            }
            bool sameWorkspace = liveSessions.Any(delegate(
                GrokActiveSessionRef session)
            {
                return session != null && String.Equals(
                    NormalizeDirectory(session.WorkingDirectory), snapshotDirectory,
                    StringComparison.OrdinalIgnoreCase);
            });
            if (!sameWorkspace)
            {
                return false;
            }

            // Grok may replace one conversation id while multiple terminals share
            // one process. Open turn evidence is authoritative; recent hooks are
            // only a bounded bridge while active_sessions.json catches up.
            return (turnState != null && turnState.IsOpen) ||
                snapshot.LastEventUtc >= now.AddMinutes(-10);
        }

        private static string NormalizeDirectory(string path)
        {
            if (String.IsNullOrWhiteSpace(path))
            {
                return String.Empty;
            }
            try
            {
                return Path.GetFullPath(path.Trim()).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().TrimEnd('/', '\\');
            }
        }

        /// <summary>
        /// Testable Grok focus aggregate: filters Agent==Grok, Done ~8s, Error ~1h.
        /// Empty sessions → Idle (standby is applied in RefreshState via HasLiveSession).
        /// </summary>
        internal static AggregateSnapshot BuildGrokAggregateForTest(
            IList<SessionSnapshot> allSessions,
            bool paused,
            ISet<string> liveSessionIds,
            DateTime now)
        {
            List<GrokActiveSessionRef> liveSessions = liveSessionIds == null
                ? new List<GrokActiveSessionRef>()
                : liveSessionIds.Select(delegate(string sessionId)
                {
                    return new GrokActiveSessionRef { SessionId = sessionId };
                }).ToList();
            return BuildGrokAggregateForTest(allSessions, paused, liveSessions,
                new Dictionary<string, GrokSessionTurnState>(
                    StringComparer.OrdinalIgnoreCase), now);
        }

        internal static AggregateSnapshot BuildGrokAggregateForTest(
            IList<SessionSnapshot> allSessions,
            bool paused,
            IList<GrokActiveSessionRef> liveSessions,
            IDictionary<string, GrokSessionTurnState> turnStates,
            DateTime now)
        {
            bool present = liveSessions != null && liveSessions.Count > 0;
            List<SessionSnapshot> source = allSessions == null
                ? new List<SessionSnapshot>()
                : allSessions.Where(delegate(SessionSnapshot snapshot)
                {
                    return snapshot != null && snapshot.Agent == AgentKind.Grok;
                }).ToList();

            List<SessionSnapshot> sessions = source
                .Where(delegate(SessionSnapshot snapshot)
                {
                    return IsHookActivitySessionVisible(
                        snapshot,
                        now,
                        IsGrokHookSessionLive(snapshot, liveSessions,
                            turnStates, now));
                })
                .OrderBy(delegate(SessionSnapshot snapshot)
                {
                    return CodexSessionMonitor.StatePriority(snapshot.State);
                })
                .ThenByDescending(delegate(SessionSnapshot snapshot)
                {
                    return snapshot.LastEventUtc;
                })
                .ToList();

            AggregateSnapshot result = new AggregateSnapshot();
            result.FocusedAgent = AgentKind.Grok;
            result.Sessions = sessions;
            // Empty + present → standby copy; visual STANDBY is applied in RefreshState.
            if (paused)
            {
                result.State = HaloState.Idle;
                result.Label = "PAUSED";
                result.Detail = "Monitoring paused";
                return result;
            }
            if (sessions.Count == 0)
            {
                result.State = HaloState.Idle;
                result.Label = CodexSessionMonitor.StateLabel(HaloState.Idle);
                result.Detail = present
                    ? L10n.Instance["status.standby_grok"]
                    : L10n.Instance["status.offline_grok"];
                return result;
            }
            SessionSnapshot primary = sessions[0];
            result.State = primary.State;
            result.Label = CodexSessionMonitor.StateLabel(primary.State);
            result.Detail = sessions.Count == 1
                ? primary.ProjectName + " · " + primary.Action
                : primary.ProjectName + " +" +
                    (sessions.Count - 1).ToString(CultureInfo.InvariantCulture);
            return result;
        }

        private void BuildTrayMenu()
        {
            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
            Forms.ToolStripMenuItem topmost = new Forms.ToolStripMenuItem(L10n.Instance["menu.always_on_top"]);
            topmost.Checked = settings.AlwaysOnTop;
            topmost.CheckOnClick = true;
            topmost.CheckedChanged += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    settings.AlwaysOnTop = topmost.Checked;
                    Topmost = settings.AlwaysOnTop;
                    details.Topmost = Topmost;
                    SettingsStorage.Save(settings);
                }));
            };
            menu.Items.Add(topmost);

            Forms.ToolStripMenuItem startup = new Forms.ToolStripMenuItem(L10n.Instance["menu.launch_at_startup"]);
            startup.Checked = StartupManager.IsEnabled();
            startup.CheckOnClick = true;
            startup.CheckedChanged += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    StartupManager.SetEnabled(startup.Checked);
                }));
            };
            menu.Items.Add(startup);

            Forms.ToolStripMenuItem pause = new Forms.ToolStripMenuItem(L10n.Instance["menu.pause_monitor"]);
            pause.Checked = settings.Paused;
            pause.CheckOnClick = true;
            pause.CheckedChanged += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    settings.Paused = pause.Checked;
                    UpdateFocusedAgentMonitoring();
                    if (settings.Paused)
                    {
                        SuspendFocusedUsageProviders();
                    }
                    else
                    {
                        ConfigureFocusedUsageProvider(settings.GetFocusedAgent());
                    }
                    RefreshState();
                }));
            };
            menu.Items.Add(pause);
            var switchOnAttention = new Forms.ToolStripMenuItem(L10n.Instance["menu.auto_switch_attention"])
            {
                CheckOnClick = true, Checked = settings.AutoSwitchOnAttention
            };
            switchOnAttention.Click += delegate
            {
                bool enable = switchOnAttention.Checked;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    settings.AutoSwitchOnAttention = enable;
                    attentionAutoSwitch.Reset();
                    nextAttentionPollUtc = DateTime.MinValue;
                    UpdateFocusedAgentMonitoring();
                    SettingsStorage.Save(settings);
                }));
            };
            menu.Items.Add(switchOnAttention);

            Forms.ToolStripMenuItem enabledAgentMenu =
                new Forms.ToolStripMenuItem(L10n.Instance["menu.enabled_agents"]);
            var detectRunning = new Forms.ToolStripMenuItem(L10n.Instance["menu.detect_running_agents"]);
            detectRunning.Click += delegate { Dispatcher.BeginInvoke(new Action(() => DetectRunningAgents(detectRunning))); };
            enabledAgentMenu.DropDownItems.Add(detectRunning);
            enabledAgentMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
            enabledCodexAgentItem = CreateEnabledAgentItem(
                AgentKind.Codex, "Codex");
            enabledClaudeAgentItem = CreateEnabledAgentItem(
                AgentKind.ClaudeCode, "Claude Code");
            enabledGrokAgentItem = CreateEnabledAgentItem(
                AgentKind.Grok, "Grok");
            enabledPiAgentItem = CreateEnabledAgentItem(
                AgentKind.Pi, "Pi");
            enabledAgentMenu.DropDownItems.Add(enabledCodexAgentItem);
            enabledAgentMenu.DropDownItems.Add(enabledClaudeAgentItem);
            enabledAgentMenu.DropDownItems.Add(enabledGrokAgentItem);
            enabledAgentMenu.DropDownItems.Add(enabledPiAgentItem);
            enabledOpenCodeAgentItem = CreateEnabledAgentItem(AgentKind.OpenCode, "OpenCode");
            enabledAgentMenu.DropDownItems.Add(enabledOpenCodeAgentItem);
            enabledWorkBuddyAgentItem = CreateEnabledAgentItem(AgentKind.WorkBuddy, "WorkBuddy");
            enabledAgentMenu.DropDownItems.Add(enabledWorkBuddyAgentItem);
            enabledDeepSeekAgentItem = CreateEnabledAgentItem(AgentKind.DeepSeek, "DeepSeek Harness");
            enabledAgentMenu.DropDownItems.Add(enabledDeepSeekAgentItem);
            enabledAntigravityAgentItem = CreateEnabledAgentItem(AgentKind.Antigravity, "Antigravity");
            enabledAgentMenu.DropDownItems.Add(enabledAntigravityAgentItem);
            menu.Items.Add(enabledAgentMenu);

            Forms.ToolStripMenuItem agentMenu =
                new Forms.ToolStripMenuItem(L10n.Instance["menu.focus_target"]);
            codexAgentItem = new Forms.ToolStripMenuItem("Codex");
            claudeAgentItem = new Forms.ToolStripMenuItem("Claude Code");
            grokAgentItem = new Forms.ToolStripMenuItem("Grok");
            piAgentItem = new Forms.ToolStripMenuItem("Pi");
            codexAgentItem.Click += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetFocusedAgent(AgentKind.Codex);
                }));
            };
            claudeAgentItem.Click += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetFocusedAgent(AgentKind.ClaudeCode);
                }));
            };
            grokAgentItem.Click += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetFocusedAgent(AgentKind.Grok);
                }));
            };
            piAgentItem.Click += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetFocusedAgent(AgentKind.Pi);
                }));
            };
            agentMenu.DropDownItems.Add(codexAgentItem);
            agentMenu.DropDownItems.Add(claudeAgentItem);
            agentMenu.DropDownItems.Add(grokAgentItem);
            agentMenu.DropDownItems.Add(piAgentItem);
            openCodeAgentItem = new Forms.ToolStripMenuItem("OpenCode");
            openCodeAgentItem.Click += delegate { Dispatcher.BeginInvoke(new Action(delegate { SetFocusedAgent(AgentKind.OpenCode); })); };
            agentMenu.DropDownItems.Add(openCodeAgentItem);
            workBuddyAgentItem = new Forms.ToolStripMenuItem("WorkBuddy");
            workBuddyAgentItem.Click += delegate { Dispatcher.BeginInvoke(new Action(delegate { SetFocusedAgent(AgentKind.WorkBuddy); })); };
            deepSeekAgentItem = new Forms.ToolStripMenuItem("DeepSeek Harness");
            deepSeekAgentItem.Click += delegate { Dispatcher.BeginInvoke(new Action(delegate { SetFocusedAgent(AgentKind.DeepSeek); })); };
            agentMenu.DropDownItems.Add(workBuddyAgentItem);
            agentMenu.DropDownItems.Add(deepSeekAgentItem);
            antigravityAgentItem = new Forms.ToolStripMenuItem("Antigravity");
            antigravityAgentItem.Click += delegate { Dispatcher.BeginInvoke(new Action(delegate { SetFocusedAgent(AgentKind.Antigravity); })); };
            agentMenu.DropDownItems.Add(antigravityAgentItem);
            menu.Items.Add(agentMenu);

            // Language submenu
            var languageItem = new Forms.ToolStripMenuItem(L10n.Instance["menu.language"]);
            languageItem.DropDownItems.Add(CreateLanguageItem(null));  // Follow System
            languageItem.DropDownItems.Add(CreateLanguageItem("zh"));   // 中文
            languageItem.DropDownItems.Add(CreateLanguageItem("en"));   // English
            menu.Items.Add(languageItem);

            menu.Items.Add(L10n.Instance["menu.escape_offscreen"], null, delegate
            {
                Dispatcher.BeginInvoke(new Action(EscapeOffscreen));
            });

            Forms.ToolStripMenuItem sizeMenu =
                new Forms.ToolStripMenuItem(L10n.Instance["halo.size"]);
            foreach (int percent in HaloScalePresets)
            {
                int selectedPercent = percent;
                Forms.ToolStripMenuItem sizeItem = new Forms.ToolStripMenuItem(
                    percent.ToString(CultureInfo.InvariantCulture) + "%");
                sizeItem.Checked = settings.HaloScalePercent == percent;
                sizeItem.Click += delegate
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        ApplyHaloScale(selectedPercent);
                        foreach (Forms.ToolStripItem child in sizeMenu.DropDownItems)
                        {
                            Forms.ToolStripMenuItem candidate =
                                child as Forms.ToolStripMenuItem;
                            if (candidate != null)
                            {
                                candidate.Checked = candidate == sizeItem;
                            }
                        }
                    }));
                };
                sizeMenu.DropDownItems.Add(sizeItem);
            }
            menu.Items.Add(sizeMenu);

            Forms.ToolStripMenuItem preview = new Forms.ToolStripMenuItem(L10n.Instance["menu.preview_status"]);
            AddPreviewItem(preview, L10n.Instance["halo.live_status"], null);
            AddPreviewItem(preview, L10n.Instance["halo.thinking_preview"], HaloState.Thinking);
            AddPreviewItem(preview, L10n.Instance["halo.working_preview"], HaloState.Working);
            AddPreviewItem(preview, L10n.Instance["halo.done_preview"], HaloState.Done);
            AddPreviewItem(preview, L10n.Instance["halo.attention_preview"], HaloState.Attention);
            AddPreviewItem(preview, L10n.Instance["halo.error_flash_preview"], HaloState.Error,
                ErrorPresentation.Flashing);
            AddPreviewItem(preview, L10n.Instance["halo.error_bright_preview"], HaloState.Error,
                ErrorPresentation.Bright);
            AddPreviewItem(preview, L10n.Instance["halo.error_dim_preview"], HaloState.Error,
                ErrorPresentation.Dim);
            AddPreviewItem(preview, L10n.Instance["halo.idle_preview"], HaloState.Idle);
            menu.Items.Add(preview);

            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(L10n.Instance["menu.quit"], null, delegate
            {
                Dispatcher.BeginInvoke(new Action(Close));
            });
            Win11MenuRenderer.Apply(menu);
            tray.ContextMenuStrip = menu;
            UpdateAgentMenuChecks();
        }

        private void SetFocusedAgent(AgentKind agent)
        {
            if (!settings.IsAgentEnabled(agent) || settings.GetFocusedAgent() == agent)
            {
                return;
            }
            if (settings.GetFocusedAgent() != agent)
            {
                SuspendFocusedUsageProviders();
                settings.SetFocusedAgent(agent);
                SettingsStorage.Save(settings);
            }
            UpdateFocusedAgentMonitoring();
            ConfigureFocusedUsageProvider(agent);
            RefreshState();
            if (!settings.Paused && !demoState.HasValue && settings.AutoSwitchOnAttention)
                attentionAutoSwitch.Observe(new[] { aggregate }, new HashSet<AgentKind>(settings.GetEnabledAgents()), agent);
            if (details.IsVisible)
            {
                PositionDetails();
            }
        }

        private void UpdateAgentMenuChecks()
        {
            if (codexAgentItem == null || claudeAgentItem == null ||
                grokAgentItem == null || piAgentItem == null)
            {
                return;
            }
            AgentKind focused = settings.GetFocusedAgent();
            codexAgentItem.Checked = focused == AgentKind.Codex;
            claudeAgentItem.Checked = focused == AgentKind.ClaudeCode;
            grokAgentItem.Checked = focused == AgentKind.Grok;
            piAgentItem.Checked = focused == AgentKind.Pi;
            codexAgentItem.Visible = settings.IsAgentEnabled(AgentKind.Codex);
            claudeAgentItem.Visible = settings.IsAgentEnabled(AgentKind.ClaudeCode);
            grokAgentItem.Visible = settings.IsAgentEnabled(AgentKind.Grok);
            piAgentItem.Visible = settings.IsAgentEnabled(AgentKind.Pi);
            openCodeAgentItem.Checked = focused == AgentKind.OpenCode;
            openCodeAgentItem.Visible = settings.IsAgentEnabled(AgentKind.OpenCode);
            enabledOpenCodeAgentItem.Checked = settings.IsAgentEnabled(AgentKind.OpenCode);
            workBuddyAgentItem.Checked = focused == AgentKind.WorkBuddy;
            workBuddyAgentItem.Visible = settings.IsAgentEnabled(AgentKind.WorkBuddy);
            enabledWorkBuddyAgentItem.Checked = settings.IsAgentEnabled(AgentKind.WorkBuddy);
            deepSeekAgentItem.Checked = focused == AgentKind.DeepSeek;
            deepSeekAgentItem.Visible = settings.IsAgentEnabled(AgentKind.DeepSeek);
            enabledDeepSeekAgentItem.Checked = settings.IsAgentEnabled(AgentKind.DeepSeek);
            antigravityAgentItem.Checked = focused == AgentKind.Antigravity;
            antigravityAgentItem.Visible = settings.IsAgentEnabled(AgentKind.Antigravity);
            enabledAntigravityAgentItem.Checked = settings.IsAgentEnabled(AgentKind.Antigravity);

            if (enabledCodexAgentItem != null)
            {
                enabledCodexAgentItem.Checked =
                    settings.IsAgentEnabled(AgentKind.Codex);
                enabledClaudeAgentItem.Checked =
                    settings.IsAgentEnabled(AgentKind.ClaudeCode);
                enabledGrokAgentItem.Checked =
                    settings.IsAgentEnabled(AgentKind.Grok);
                enabledPiAgentItem.Checked =
                    settings.IsAgentEnabled(AgentKind.Pi);
            }
        }

        private Forms.ToolStripMenuItem CreateEnabledAgentItem(
            AgentKind agent, string title)
        {
            Forms.ToolStripMenuItem item = new Forms.ToolStripMenuItem(title);
            item.CheckOnClick = true;
            item.Checked = settings.IsAgentEnabled(agent);
            item.Click += delegate
            {
                bool enabled = item.Checked;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!settings.SetAgentEnabled(agent, enabled))
                    {
                        item.Checked = true;
                        return;
                    }
                    ApplyEnabledAgents();
                }));
            };
            return item;
        }

        private async void DetectRunningAgents(Forms.ToolStripMenuItem item)
        {
            if (!item.Enabled) return;
            item.Enabled = false;
            var before = settings.GetEnabledAgents();
            try
            {
                var detected = await System.Threading.Tasks.Task.Run(() => RunningAgentDetection.Scan());
                if (item.IsDisposed || !before.SequenceEqual(settings.GetEnabledAgents())) return;
                if (settings.ReplaceEnabledAgents(detected)) ApplyEnabledAgents();
                else tray.ShowBalloonTip(2500, "Agent Halo", L10n.Instance["menu.no_running_agents"], Forms.ToolTipIcon.Info);
            }
            catch (Exception ex) { SettingsStorage.Log("Running agent detection: " + ex.Message); }
            finally { if (!item.IsDisposed) item.Enabled = true; }
        }

        private void ApplyEnabledAgents()
        {
            SuspendFocusedUsageProviders();
            details.SetEnabledAgents(settings.GetEnabledAgents());
            UpdateFocusedAgentMonitoring();
            ConfigureFocusedUsageProvider(settings.GetFocusedAgent());
            SettingsStorage.Save(settings);
            UpdateAgentMenuChecks();
            RefreshState();
            if (details.IsVisible)
            {
                AggregateSnapshot detailsAggregate = displayAggregate ?? aggregate;
                details.UpdateContent(detailsAggregate, DetailsSessions(detailsAggregate));
                PositionDetails();
            }
        }

        private bool openCodePluginConfigured;
        private bool antigravityHookConfigured;
        private void UpdateFocusedAgentMonitoring()
        {
            if (!antigravityHookConfigured && settings.IsAgentEnabled(AgentKind.Antigravity) && !settings.Paused)
            {
                antigravityHookConfigured = true;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate { AntigravityHook.Configure(); });
            }
            if (!openCodePluginConfigured && settings.IsAgentEnabled(AgentKind.OpenCode) && !settings.Paused)
            {
                openCodePluginConfigured = true;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate { OpenCodePluginConfigurator.Configure(); });
            }
            if (ShouldRunCodexMonitor(settings))
            {
                monitor.Start(settings.GetFocusedAgent() != AgentKind.Codex);
            }
            else
            {
                monitor.Stop();
            }
        }

        internal static bool ShouldRunCodexMonitor(HaloSettings candidate)
        {
            return candidate != null && !candidate.Paused &&
                (candidate.GetFocusedAgent() == AgentKind.Codex || candidate.AutoSwitchOnAttention) &&
                candidate.IsAgentEnabled(AgentKind.Codex);
        }

        private void AddPreviewItem(Forms.ToolStripMenuItem parent, string title,
            HaloState? preview)
        {
            AddPreviewItem(parent, title, preview, null);
        }

        private void AddPreviewItem(Forms.ToolStripMenuItem parent, string title,
            HaloState? preview, ErrorPresentation? presentation)
        {
            Forms.ToolStripMenuItem item = new Forms.ToolStripMenuItem(title);
            item.Click += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    demoState = preview;
                    demoErrorPresentation = presentation;
                    RefreshState();
                }));
            };
            parent.DropDownItems.Add(item);
        }

        private Forms.ToolStripMenuItem CreateLanguageItem(string lang)
        {
            string title = lang != null
                ? L10n.Instance["menu.language." + lang]
                : L10n.Instance["menu.language.auto"];
            var item = new Forms.ToolStripMenuItem(title, null, OnLanguageSelected);
            item.Tag = lang;
            item.Checked = IsLanguageMenuItemChecked(lang, settings.Language);
            return item;
        }

        internal static void ConfigureLocalization(HaloSettings appSettings)
        {
            L10n.Instance.SetLanguage(appSettings == null ? null : appSettings.Language);
        }

        internal static bool IsLanguageMenuItemChecked(string itemLanguage,
            string savedLanguage)
        {
            return String.Equals(itemLanguage, savedLanguage,
                StringComparison.Ordinal);
        }

        private void OnLanguageSelected(object sender, EventArgs e)
        {
            var item = sender as Forms.ToolStripMenuItem;
            string lang = (item != null ? item.Tag : null) as string;
            settings.Language = lang;
            SettingsStorage.Save(settings);
            L10n.Instance.SetLanguage(lang);
        }

        private void BringCodexForward()
        {
            try
            {
                Process current = Process.GetCurrentProcess();
                Process candidate = Process.GetProcesses().FirstOrDefault(delegate(Process process)
                {
                    try
                    {
                        return process.Id != current.Id && process.MainWindowHandle != IntPtr.Zero &&
                            (process.ProcessName.IndexOf("codex", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             process.MainWindowTitle.IndexOf("codex", StringComparison.OrdinalIgnoreCase) >= 0);
                    }
                    catch
                    {
                        return false;
                    }
                });
                if (candidate != null)
                {
                    ShowWindow(candidate.MainWindowHandle, 9);
                    SetForegroundWindow(candidate.MainWindowHandle);
                }
            }
            catch (Exception ex)
            {
                SettingsStorage.Log("Bring Codex forward failed: " + ex.Message);
            }
        }

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            SuspendFocusedUsageProviders();
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            foregroundTimer.Stop();
            hoverHideTimer.Stop();
            if (performanceTimer != null)
            {
                performanceTimer.Stop();
            }
            SavePosition();
            details.Close();
            monitor.Dispose();
            tray.Visible = false;
            tray.Dispose();
        }

        private static System.Drawing.Icon CreateTrayIcon(DrawingColor color)
        {
            using (Bitmap bitmap = new Bitmap(32, 32))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (System.Drawing.Pen glow = new System.Drawing.Pen(
                DrawingColor.FromArgb(80, color), 7))
            using (System.Drawing.Pen ring = new System.Drawing.Pen(color, 3))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.Clear(DrawingColor.Transparent);
                graphics.DrawArc(glow, 5, 5, 22, 22, -52, 140);
                graphics.DrawArc(glow, 5, 5, 22, 22, 106, 194);
                graphics.DrawArc(ring, 5, 5, 22, 22, -52, 140);
                graphics.DrawArc(ring, 5, 5, 22, 22, 106, 194);
                IntPtr handle = bitmap.GetHicon();
                try
                {
                    return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(handle).Clone();
                }
                finally
                {
                    DestroyIcon(handle);
                }
            }
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd,
            out uint processId);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);
    }
}
