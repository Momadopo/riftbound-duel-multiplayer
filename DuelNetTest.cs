using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using WorldPoint = System.Numerics.Vector2;

namespace Riftbound
{
    /// <summary>
    /// Automated two-process network test (command line only):
    ///   host:  -nettest host [-port 7790] [-teams]
    ///   guest: -nettest join 127.0.0.1 [-port 7790]
    /// optional: -netsim delayMs,jitterMs,loss% (each side), -duration seconds, -report path.
    /// The guest plays a scripted fight (walk, strafe, sprint, stop, jumps, dodges, strikes) and reports snapshot
    /// timing, prediction corrections, input response and final agreement with the host, then both quit.
    /// </summary>
    internal sealed class DuelNetTest : MonoBehaviour
    {
        public static bool Driving { get; private set; }

        private LanDuelSession session;
        private string mode, report, address;
        private ushort port = 7790;
        private float duration = 25f;
        private float started = -1f, connectStarted, lastSnapshotTime = -1f;
        private int fightTicks, lastSnapshots, errors;
        private float lastAgreement = -1f;
        private readonly List<float> gaps = new List<float>(2048);
        private readonly List<float> corrections = new List<float>(2048);
        private int responseProbe = -1, predictedResponse = -1, hostResponse = -1;
        private WorldPoint probeStart, probePredicted;
        private bool finished, readied, hosting;
        private readonly StringBuilder log = new StringBuilder();

        public static bool Requested(out string[] args)
        {
            args = Environment.GetCommandLineArgs();
            return Array.IndexOf(args, "-nettest") >= 0;
        }

        public void Begin(LanDuelSession duel, string[] args)
        {
            session = duel;
            Driving = true;
            int i = Array.IndexOf(args, "-nettest");
            mode = i + 1 < args.Length ? args[i + 1] : "host";
            address = i + 2 < args.Length ? args[i + 2] : "127.0.0.1";
            report = Arg(args, "-report") ?? Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".", $"nettest-{mode}.txt");
            hosting = mode.StartsWith("host", StringComparison.Ordinal);
            if (ushort.TryParse(Arg(args, "-port"), out ushort p)) port = p;
            if (float.TryParse(Arg(args, "-duration"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float d)) duration = d;
            Application.logMessageReceived += (text, trace, type) =>
            {
                if (type == LogType.Error || type == LogType.Exception) { errors++; log.AppendLine("ERROR " + text); }
            };
            Application.wantsToQuit += () =>
            {
                // A quit the test did not ask for (window closed, menu Quit): still write a report saying so.
                if (!finished)
                {
                    log.AppendLine("unrequested quit at " + Time.unscaledTime.ToString("F1") + " s; managed stack: " + Environment.StackTrace);
                    Finish("quit requested outside the test");
                }
                return true;
            };
            connectStarted = Time.unscaledTime;
            switch (mode)
            {
                case "host": session.Host("127.0.0.1", port); break;
                case "join": session.Join(address, port); break;
            }
        }

        private void Update()
        {
            if (finished) return;
            float now = Time.unscaledTime;
            if (now - connectStarted > duration + 60f) { Finish("TIMEOUT state " + session.State + " notice " + session.Notice); return; }
            if (session.State == SessionPhase.Offline && now - connectStarted > 3f)
            {
                Finish((started > 0f ? "disconnected: " : "connection failed: ") + session.Notice);
                return;
            }

            var snapshot = session.Snapshot;
            bool host = session.IsHost;
            if (session.State != SessionPhase.Lobby) return;
            if(host && snapshot.Phase==DuelPhase.Lobby && snapshot.Mode==0 && Array.IndexOf(Environment.GetCommandLineArgs(),"-teams")>=0)
            { session.Configure(1); return; }
            if (snapshot.Phase == DuelPhase.Lobby && session.BothConnected && !readied)
            {
                readied = true;
                session.Select((Hero)((session.Seat+1)%5));
                session.Ready();
            }
            if (host && snapshot.Phase == DuelPhase.Lobby && snapshot.ReadyMask == snapshot.Full)
                session.Begin();
            if (!host && session.SnapshotsReceived != lastSnapshots)
            {
                if (lastSnapshotTime > 0f && snapshot.Phase == DuelPhase.Fighting) gaps.Add((now - lastSnapshotTime) * 1000f);
                lastSnapshotTime = now;
                lastSnapshots = session.SnapshotsReceived;
                if (session.Prediction.Active) corrections.Add(session.Prediction.LastCorrection);
            }
            // Cached while connected: a disconnect clears the session before Finish can read it.
            if (!host && session.Prediction.Active)
                lastAgreement = WorldPoint.Distance(session.Prediction.Position, snapshot.FighterAt(session.Seat).Position);
            if (snapshot.Phase == DuelPhase.Fighting && started < 0f) started = now;
            // The host lingers a little so the guest (which starts later by the latency) finishes and reports first.
            if (started > 0f && now - started > duration + (host ? 3f : 0f)) Finish("done");
        }

        private void FixedUpdate()
        {
            if (finished || session == null || session.State != SessionPhase.Lobby) return;
            var snapshot = session.Snapshot;
            if (snapshot.Phase != DuelPhase.Fighting) return;
            int t = fightTicks++;
            int seat = session.Seat;
            var self = snapshot.FighterAt(seat);
            var rival = snapshot.FighterAt(snapshot.Rival(seat));
            WorldPoint toRival = rival.Position - self.Position;
            WorldPoint aim = toRival.LengthSquared() > 0.01f ? WorldPoint.Normalize(toRival) : WorldPoint.UnitX;

            if(t==0) log.AppendLine($"Seat {seat} roster {snapshot.Count} element {self.Element.Type}");
            if(t==12) session.SendAction(CombatAction.Skill,-aim);
            if(t==55) log.AppendLine($"R1 check P{seat+1} cooldown {self.SkillTicks}, HP {self.Health}");
            if(t%100==72) session.SendAction(CombatAction.ElementAttack,aim);
            if (session.IsHost)
            {
                // Host: slow circling with occasional strikes, so the guest has a moving target.
                float a = t * 0.012f;
                session.SendMovement(new WorldPoint(MathF.Cos(a), MathF.Sin(a)) * 0.5f, aim);
                if (t % 150 == 75 && toRival.Length() < 2.6f) session.SendAction(CombatAction.Strike, aim);
                return;
            }

            // Guest script, 8 s cycle at 60 Hz.
            int c = t % 480;
            var prediction = session.Prediction;
            if (c == 60 && prediction.Active && responseProbe < 0)
            {
                responseProbe = t;
                probeStart = self.Position;
                probePredicted = prediction.Position;
            }
            WorldPoint move = WorldPoint.Zero;
            bool sprint = false;
            if (c < 60) move = WorldPoint.Zero;                                   // stand (response probe start)
            else if (c < 150) move = aim;                                          // walk toward rival
            else if (c < 240) move = new WorldPoint(-aim.Y, aim.X);               // strafe
            else if (c < 320) { move = new WorldPoint(aim.Y, -aim.X) * 0.7f + aim * 0.7f; sprint = true; }
            else if (c < 360) move = WorldPoint.Zero;                              // stop
            else move = -aim;                                                      // back off
            session.SendMovement(move, aim, sprint);
            if (c == 100 || c == 200 || c == 216) session.SendAction(CombatAction.Jump, aim);
            if (c == 290) session.SendAction(CombatAction.Dodge, aim);
            if ((c == 130 || c == 140) && toRival.Length() < 2.4f) session.SendAction(CombatAction.Strike, aim);

            // Response probe: ticks from the first walking input (c == 60, after standing still) until the drawn
            // fighter moves. 1 = it moves on the very tick the input is sent. Positions are recorded before that input.
            if (responseProbe >= 0)
            {
                if (predictedResponse < 0 && WorldPoint.Distance(prediction.Position, probePredicted) > 0.001f) predictedResponse = t - responseProbe + 1;
                if (hostResponse < 0 && WorldPoint.Distance(self.Position, probeStart) > 0.001f) hostResponse = t - responseProbe + 1;
            }
        }

        private void Finish(string reason)
        {
            finished = true;
            var text = new StringBuilder();
            text.AppendLine($"== nettest {mode} {string.Join(" ", Environment.GetCommandLineArgs(), 1, Environment.GetCommandLineArgs().Length - 1)}");
            text.AppendLine($"result {reason}; errors {errors}");
            if (!hosting)                                                      // the session may already be closed
            {
                gaps.Sort();
                corrections.Sort();
                float P(List<float> l, float q) => l.Count == 0 ? -1 : l[Mathf.Clamp((int)(l.Count * q), 0, l.Count - 1)];
                float agree = lastAgreement;
                text.AppendLine($"snapshots {lastSnapshots} gap ms median {P(gaps, 0.5f):F1} p95 {P(gaps, 0.95f):F1} max {P(gaps, 1f):F1}");
                text.AppendLine($"prediction corrections n {corrections.Count} median {P(corrections, 0.5f) * 100:F1} cm p95 {P(corrections, 0.95f) * 100:F1} cm max {P(corrections, 1f) * 100:F1} cm; snaps {session.Prediction.Snaps}");
                text.AppendLine($"input response: predicted {predictedResponse} ticks, host-confirmed {hostResponse} ticks ({hostResponse * 1000f / 60f:F0} ms)");
                text.AppendLine($"final predicted-vs-host distance {agree * 100:F1} cm (host snapshot is older by the round trip)");
            }
            text.Append(log);
            if (report != null) File.AppendAllText(report, text.ToString());
            session.Leave();
            Invoke(nameof(Quit), 1.5f);
        }

        private void Quit() => Application.Quit();

        private static string Arg(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
