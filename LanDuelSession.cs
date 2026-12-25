using System;
using System.Linq;
using System.Text;
using Unity.Collections;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using WorldPoint = System.Numerics.Vector2;

namespace Riftbound
{
    internal enum SessionPhase { Offline, Connecting, Lobby }

    [RequireComponent(typeof(NetworkManager), typeof(UnityTransport))]
    internal sealed class LanDuelSession : MonoBehaviour
    {
        // 30 Hz snapshots: each is the complete match state, so they travel unreliable-sequenced and a lost
        // packet never stalls the ones behind it (reliable delivery caused head-of-line stalls on the internet).
        private const int SnapshotInterval = DuelRules.TicksPerSecond / 30;
        private readonly GuestInputBuffer[] buffers = { null, new GuestInputBuffer(), new GuestInputBuffer(), new GuestInputBuffer() };
        private DuelIntent lastMove;
        private readonly Action<DuelIntent>[] applyGuest = new Action<DuelIntent>[4];
        private readonly GuestPredictor predictor = new GuestPredictor();
        private int predictedRound = -1;
        private NetSimulator simulator;
        private NetworkManager network;
        private UnityTransport transport;
        private byte[] buildRules;
        private readonly RoomLadder ladder = new RoomLadder();
        private DuelMatch authority;
        private ComputerDuel computer;
        private DuelSnapshot current;
        private readonly ulong?[] peers = new ulong?[4], reservations = new ulong?[4];
        private byte connected=1;
        private uint sequence;
        private readonly uint[] guestLobbySequence=new uint[4];
        private float connectDeadline;
        private bool shouldShutdown;

        public SessionPhase State { get; private set; }
        public bool IsHost => authority != null;
        public bool IsSolo => computer != null;
        public bool BothConnected => IsHost ? IsSolo || connected == (1<<authority.Count)-1 : State == SessionPhase.Lobby;
        public bool CanConnect => State == SessionPhase.Offline && !shouldShutdown &&
            !network.ShutdownInProgress && !network.IsListening;
        public int Seat => IsHost ? 0 : current.Viewer;
        public DuelSnapshot Snapshot
        {
            get
            {
                if(!IsHost) return current;
                var snapshot=authority.Snapshot();
                if(snapshot.Mode>=2 && snapshot.Phase==DuelPhase.Results) snapshot.Ladder=ladder.Results(0);
                snapshot.Connected=IsSolo?(byte)3:connected;
                return snapshot;
            }
        }
        public void Skin(byte value) => Submit(IntentKind.Skin,value,default,default);
        public void Assist(byte value) => Submit(IntentKind.Assist,value,default,default);
        public void Configure(byte mode)
        {
            if(!IsHost || IsSolo || ((mode&1)==0 && ((connected&12)!=0 || reservations[2]!=null || reservations[3]!=null))) return;
            authority.Configure(mode);
        }
        public string Notice { get; private set; } = string.Empty;
        /// <summary>Client-side prediction of the guest's own fighter (inactive on the host).</summary>
        public GuestPredictor Prediction => predictor;
        /// <summary>Correction applied to the prediction since the renderer last read it (smoothed by the view).</summary>
        public Vector2 ConsumeCorrection()
        {
            var value = pendingCorrection;
            pendingCorrection = Vector2.zero;
            return value;
        }
        private Vector2 pendingCorrection;
        /// <summary>Snapshots received from the host (diagnostics).</summary>
        public int SnapshotsReceived { get; private set; }

        private void Awake()
        {
            network = GetComponent<NetworkManager>();
            transport = GetComponent<UnityTransport>();
            buildRules = Encoding.ASCII.GetBytes($"Riftbound-Duel/{Application.version}/demo-rules-4");
            network.NetworkConfig = new NetworkConfig
            {
                NetworkTransport = transport, ConnectionApproval = true,
                EnableSceneManagement = false, TickRate = 30, ConnectionData = buildRules.Concat(BitConverter.GetBytes(RoomLadder.Profile)).ToArray()
            };
            network.ConnectionApprovalCallback = Approve;
            network.OnClientConnectedCallback += Connected;
            network.OnClientDisconnectCallback += Disconnected;
            network.OnTransportFailure += TransportFailed;
            simulator = NetSimulator.FromCommandLine();
            for(int i=1;i<4;i++) { int seat=i; applyGuest[i]=intent=>ApplyIntent(seat,intent); }
        }

        public void PlayComputer()
        {
            if (!CanConnect)
                return;

            computer = new ComputerDuel();
            authority = computer.Match;
            State = SessionPhase.Lobby;
            Notice = "VS COMPUTER    /    Pick your fighter, then start the duel.";
        }

        public void SetSoloPaused(bool paused)
        {
            if (IsSolo)
                computer.Paused = paused;
        }

        public void Host(string address, ushort port)
        {
            if (!CanConnect)
                return;

            transport.SetConnectionData(address, port, address);
            ladder.Open();
            authority = new DuelMatch();
            if (!network.StartHost())
            {
                Close("Hosting failed. Check the adapter and port, then retry.");
                return;
            }

            network.CustomMessagingManager.RegisterNamedMessageHandler(DuelWire.IntentMessage, ReceiveIntent);
            State = SessionPhase.Lobby;
            Notice = $"Waiting for Player 2  ·  {address}:{port}";
        }

        public void Join(string address, ushort port)
        {
            if (!CanConnect)
                return;

            string normalized = LanAddress.NormalizeIPv4(address);
            if (normalized == null)
            {
                Notice = "Enter a valid IPv4 address with four numbers from 0 to 255.";
                return;
            }

            transport.SetConnectionData(normalized, port);
            State = SessionPhase.Connecting;
            Notice = $"Connecting to {normalized}:{port}…";
            connectDeadline = Time.unscaledTime + 12f;
            if (network.StartClient())
                network.CustomMessagingManager.RegisterNamedMessageHandler(DuelWire.SnapshotMessage, ReceiveSnapshot);
            else
                Close("The client could not start. Check the network and retry.");
        }

        public void Select(Hero hero)
        {
            if (IsSolo) computer.Select(hero);
            else Submit(IntentKind.Select, (byte)hero, default, default);
        }

        public void Ready()
        {
            if (IsSolo) computer.Begin();
            else Submit(IntentKind.Ready, 0, default, default);
        }

        public void Rematch()
        {
            if (IsSolo) computer.Rematch();
            else Submit(IntentKind.Rematch, 0, default, default);
        }

        public void SendMovement(WorldPoint movement, WorldPoint aim, bool sprint = false)
        {
            uint sent = Submit(IntentKind.Move, (byte)(sprint ? 1 : 0), movement, aim);
            if (sent != 0 && predictor.Active && current.Phase == DuelPhase.Fighting)
                predictor.Step(sent, (movement, aim, sprint), current.FighterAt(current.Rival(Seat)).Position);
        }

        public void SendAction(CombatAction action, WorldPoint aim)
        {
            if (Submit(IntentKind.Action, (byte)action, default, aim) != 0 && predictor.Active)
                predictor.Action(action, aim);
        }

        public void Begin()
        {
            if (IsSolo)
                computer.Begin();
            else if (IsHost && BothConnected)
                authority.Start();
        }

        public void Leave() => Close(IsSolo ? string.Empty : "Left the duel.");

        private void Update()
        {
            if (shouldShutdown)
            {
                shouldShutdown = false;
                if (network.IsListening && !network.ShutdownInProgress)
                    network.Shutdown();
            }

            if (State == SessionPhase.Connecting && Time.unscaledTime >= connectDeadline)
                Close("Connection timed out. Check the host address, port, and LAN.");
            simulator?.Flush(network);
        }

        private void FixedUpdate()
        {
            if (IsSolo)
            {
                computer.Step();
                return;
            }
            if (!IsHost || !network.IsListening)
                return;

            for(int i=1;i<authority.Count;i++)
                if(peers[i].HasValue)
                {
                    authority.SetLatency(i,(int)Math.Min(8UL,transport.GetCurrentRtt(peers[i].Value)*30/1000+2));
                    buffers[i].Drain(applyGuest[i]);
                }
            bool fighting=authority.Phase==DuelPhase.Fighting;
            authority.Step();
            if(fighting && authority.Phase==DuelPhase.Results && authority.Mode>=2)
                ladder.Record(authority.Snapshot());
            if (authority.Tick % SnapshotInterval == 0)
                for(int i=1;i<authority.Count;i++) if(peers[i].HasValue) SendSnapshot(peers[i].Value,i);
            simulator?.Flush(network);
        }

        private void Approve(NetworkManager.ConnectionApprovalRequest request, NetworkManager.ConnectionApprovalResponse response)
        {
            bool localHost = request.ClientNetworkId == NetworkManager.ServerClientId;
            bool compatible = localHost || (request.Payload != null && request.Payload.Length==buildRules.Length+4 && request.Payload.Take(buildRules.Length).SequenceEqual(buildRules));
            int seat=1;
            while(seat<authority.Count && (peers[seat]!=null || reservations[seat]!=null)) seat++;
            bool seatAvailable=seat<authority.Count && authority.Phase==DuelPhase.Lobby;
            response.Approved = compatible && (localHost || seatAvailable);
            response.CreatePlayerObject = false;
            if (!response.Approved)
                response.Reason = compatible ? "The room is full or already fighting." : "Build or rules version mismatch.";
            else if (!localHost)
            {
                ladder.Join(seat,BitConverter.ToInt32(request.Payload,buildRules.Length));
                reservations[seat] = request.ClientNetworkId;
            }
        }

        private void Connected(ulong client)
        {
            int seat=Array.IndexOf(reservations,(ulong?)client);
            if(!IsHost || seat<1) return;
            peers[seat]=client;
            reservations[seat]=null;
            connected|=(byte)(1<<seat);
            Notice=$"Player {seat+1} connected";
        }

        private void Disconnected(ulong client)
        {
            if (State == SessionPhase.Offline || shouldShutdown)
                return;
            if (IsHost)
            {
                int seat=Array.IndexOf(reservations,(ulong?)client);
                if(seat>0) reservations[seat]=null;
                seat=Array.IndexOf(peers,(ulong?)client);
                if(seat>0) Close($"Player {seat+1} disconnected.");
                return;
            }

            string reason = network.DisconnectReason;
            Close(string.IsNullOrEmpty(reason) ? "Disconnected from the host." : reason);
        }

        private void TransportFailed() => Close("LAN transport failed. Check the adapter and port, then retry.");

        private void Close(string notice)
        {
            shouldShutdown = !IsSolo;
            computer = null;
            for(int i=1;i<4;i++) buffers[i].Clear();
            lastMove = default;
            predictor.Stop();
            predictedRound = -1;
            pendingCorrection = Vector2.zero;
            SnapshotsReceived = 0;
            simulator?.Clear();
            State = SessionPhase.Offline;
            authority = null;
            current = default;
            Array.Clear(peers,0,4); Array.Clear(reservations,0,4);
            Array.Clear(guestLobbySequence,0,4); sequence=0; connected=1; current=default;
            Notice = notice;
        }

        private uint Submit(IntentKind kind, byte choice, WorldPoint movement, WorldPoint aim)
        {
            if (State != SessionPhase.Lobby)
                return 0;

            var intent = new DuelIntent
            {
                Kind = kind, Choice = choice, Round = Snapshot.Round, Sequence = ++sequence,
                Move = movement, Aim = aim
            };
            if (kind == IntentKind.Move)
            {
                if (lastMove.Round == intent.Round && lastMove.Sequence != 0)
                {
                    intent.PreviousSequence = lastMove.Sequence;
                    intent.PreviousChoice = lastMove.Choice;
                    intent.PreviousMove = lastMove.Move;
                    intent.PreviousAim = lastMove.Aim;
                }
                lastMove = intent;
            }
            if (IsHost)
            {
                ApplyIntent(0, intent);
                return intent.Sequence;
            }

            using var writer = new FastBufferWriter(DuelWire.IntentBytes, Allocator.Temp);
            DuelWire.Write(writer, intent);
            var delivery = kind == IntentKind.Move ? NetworkDelivery.UnreliableSequenced : NetworkDelivery.ReliableSequenced;
            Send(DuelWire.IntentMessage, NetworkManager.ServerClientId, writer, delivery);
            return intent.Sequence;
        }

        private void Send(string message, ulong target, FastBufferWriter writer, NetworkDelivery delivery)
        {
            if (simulator != null)
                simulator.Enqueue(message, target, writer, delivery);
            else
                network.CustomMessagingManager.SendNamedMessage(message, target, writer, delivery);
        }

        private void ReceiveIntent(ulong sender, FastBufferReader reader)
        {
            int seat=Array.IndexOf(peers,(ulong?)sender);
            if (!IsHost || seat<1 || reader.Length - reader.Position != DuelWire.IntentBytes)
                return;

            var intent = DuelWire.ReadIntent(ref reader);
            if (intent.Kind == IntentKind.Move || intent.Kind == IntentKind.Action)
                buffers[seat].Add(intent, applyGuest[seat]);
            else if (intent.Sequence > guestLobbySequence[seat])
            {
                guestLobbySequence[seat] = intent.Sequence;
                ApplyIntent(seat, intent);
            }
        }

        private void ApplyIntent(int seat, DuelIntent intent)
        {
            if (intent.Round != authority.Round)
                return;

            switch (intent.Kind)
            {
                case IntentKind.Move: authority.Movement(seat, intent.Round, intent.Sequence, (intent.Move, intent.Aim, intent.Choice == 1)); break;
                case IntentKind.Action: authority.Action(seat, intent.Round, intent.Sequence, ((CombatAction)intent.Choice, intent.Aim)); break;
                case IntentKind.Skin: authority.Customize(seat,skin:intent.Choice); break;
                case IntentKind.Assist: authority.Customize(seat,assist:intent.Choice); break;
                case IntentKind.Select: authority.SelectHero(seat, (Hero)intent.Choice); break;
                case IntentKind.Ready: authority.ToggleReady(seat); break;
                case IntentKind.Rematch: authority.VoteRematch(seat); break;
            }
        }

        private void SendSnapshot(ulong client,int seat)
        {
            using var writer = new FastBufferWriter(DuelWire.SnapshotBytes, Allocator.Temp);
            var snapshot=Snapshot; snapshot.Viewer=(byte)seat;
            if(snapshot.Ladder!=null) snapshot.Ladder=ladder.Results(seat);
            DuelWire.Write(writer, snapshot);
            Send(DuelWire.SnapshotMessage, client, writer, NetworkDelivery.UnreliableSequenced);
        }

        private void ReceiveSnapshot(ulong sender, FastBufferReader reader)
        {
            if (sender != NetworkManager.ServerClientId || State == SessionPhase.Offline ||
                reader.Length - reader.Position > DuelWire.SnapshotBytes || reader.Length-reader.Position<201)
                return;

            var snapshot = DuelWire.ReadSnapshot(ref reader);
            if (snapshot.Tick <= current.Tick)
                return;

            current = snapshot;
            SnapshotsReceived++;
            State = SessionPhase.Lobby;
            Notice = "Connected to Player 1.";
            UpdatePrediction(snapshot);
        }

        private void UpdatePrediction(DuelSnapshot snapshot)
        {
            var self = snapshot.FighterAt(Seat);
            if (snapshot.Phase != DuelPhase.Fighting || self.Health <= 0)
            {
                predictor.Stop();
                predictedRound = -1;
                return;
            }
            if (!predictor.Active || predictedRound != snapshot.Round)
            {
                predictor.Reset(self, Seat);
                predictedRound = snapshot.Round;
                return;
            }
            var correction = predictor.Reconcile(self);
            pendingCorrection += new Vector2(correction.X, correction.Y);
        }
    }
}
