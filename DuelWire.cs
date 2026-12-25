using System.Numerics;
using Unity.Netcode;

namespace Riftbound
{
    internal static class DuelWire
    {
        public const string IntentMessage = "riftbound.intent";
        public const string SnapshotMessage = "riftbound.snapshot";
        public const int IntentBytes = 47;
        public const int SnapshotBytes = 19 + 4 * 123 + 48;

        public static void Write(FastBufferWriter writer, DuelIntent intent)
        {
            writer.WriteValueSafe((byte)intent.Kind);
            writer.WriteValueSafe(intent.Choice);
            writer.WriteValueSafe(intent.Round);
            writer.WriteValueSafe(intent.Sequence);
            WritePoint(writer, intent.Move);
            WritePoint(writer, intent.Aim);
            writer.WriteValueSafe(intent.PreviousSequence);
            writer.WriteValueSafe(intent.PreviousChoice);
            WritePoint(writer, intent.PreviousMove);
            WritePoint(writer, intent.PreviousAim);
        }

        public static DuelIntent ReadIntent(ref FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte kind);
            reader.ReadValueSafe(out byte choice);
            reader.ReadValueSafe(out int round);
            reader.ReadValueSafe(out uint sequence);
            var move = ReadPoint(ref reader);
            var aim = ReadPoint(ref reader);
            reader.ReadValueSafe(out uint previous);
            reader.ReadValueSafe(out byte previousChoice);
            return new DuelIntent
            {
                Kind = (IntentKind)kind, Choice = choice, Round = round, Sequence = sequence, Move = move, Aim = aim,
                PreviousSequence = previous, PreviousChoice = previousChoice,
                PreviousMove = ReadPoint(ref reader), PreviousAim = ReadPoint(ref reader)
            };
        }

        public static void Write(FastBufferWriter writer, DuelSnapshot snapshot)
        {
            writer.WriteValueSafe(snapshot.Round);
            writer.WriteValueSafe(snapshot.Tick);
            writer.WriteValueSafe(snapshot.PhaseTicks);
            writer.WriteValueSafe(snapshot.ReadyMask);
            writer.WriteValueSafe(snapshot.RematchMask);
            writer.WriteValueSafe((byte)snapshot.Phase);
            writer.WriteValueSafe((byte)snapshot.Outcome);
            writer.WriteValueSafe(snapshot.Mode);
            writer.WriteValueSafe(snapshot.Viewer);
            writer.WriteValueSafe(snapshot.Connected);
            if(snapshot.Mode>=2 && snapshot.Phase==DuelPhase.Results)
                for(int i=0;i<12;i++) writer.WriteValueSafe(snapshot.Ladder?[i]??0);
            for(int i=0;i<snapshot.Count;i++)
                WriteFighter(writer,snapshot.FighterAt(i),snapshot.FighterAt(snapshot.Viewer).Position);
        }

        public static DuelSnapshot ReadSnapshot(ref FastBufferReader reader)
        {
            reader.ReadValueSafe(out int round);
            reader.ReadValueSafe(out int tick);
            reader.ReadValueSafe(out int phaseTicks);
            reader.ReadValueSafe(out byte ready);
            reader.ReadValueSafe(out byte rematch);
            reader.ReadValueSafe(out byte phase);
            reader.ReadValueSafe(out byte outcome);
            reader.ReadValueSafe(out byte mode);
            reader.ReadValueSafe(out byte viewer);
            reader.ReadValueSafe(out byte connected);
            int[] scores=null;
            if(mode>=2 && phase==(byte)DuelPhase.Results)
            {
                scores=new int[12];
                for(int i=0;i<12;i++) reader.ReadValueSafe(out scores[i]);
            }
            return new DuelSnapshot
            {
                Round = round, Tick = tick, PhaseTicks = phaseTicks, ReadyMask = ready,
                RematchMask = rematch, Phase = (DuelPhase)phase, Outcome = (DuelOutcome)outcome,
                Ladder=scores, Mode=mode, Viewer=viewer, Connected=connected,
                PlayerOne = ReadFighter(ref reader), PlayerTwo = ReadFighter(ref reader),
                PlayerThree=(mode&1)==1?ReadFighter(ref reader):default,
                PlayerFour=(mode&1)==1?ReadFighter(ref reader):default
            };
        }

        private static void WriteFighter(FastBufferWriter writer, FighterSnapshot fighter, Vector2 observer)
        {
            writer.WriteValueSafe((byte)fighter.Hero);
            writer.WriteValueSafe(fighter.Height);
            writer.WriteValueSafe(fighter.VerticalSpeed);
            writer.WriteValueSafe(fighter.Jumps);
            writer.WriteValueSafe((byte)((int)fighter.Style | ((int)fighter.Profile<<4)));
            writer.WriteValueSafe(fighter.Chain);
            writer.WriteValueSafe((byte)(fighter.Sprinting ? 1 : 0));
            writer.WriteValueSafe((byte)fighter.Cue);
            writer.WriteValueSafe((byte)((fighter.Dodging ? 1 : 0) | (fighter.HasBolt ? 2 : 0) | (fighter.LastHitCombo << 2) | ((int)fighter.FollowUp << 6)));
            writer.WriteValueSafe(fighter.DodgeTicks);
            writer.WriteValueSafe(fighter.StunTicks);
            writer.WriteValueSafe(fighter.HitStyle);
            writer.WriteValueSafe(fighter.Health);
            writer.WriteValueSafe(fighter.SkillTicks);
            writer.WriteValueSafe(fighter.MarkTicks);
            writer.WriteValueSafe(fighter.HitsTaken);
            writer.WriteValueSafe(fighter.CueTicks);
            WritePoint(writer, fighter.Position);
            WritePoint(writer, fighter.Aim);
            WritePoint(writer, fighter.CuePoint);
            WritePoint(writer, fighter.BoltPosition);
            writer.WriteValueSafe(fighter.MoveAck);
            var e=fighter.Element;
            if(Vector2.DistanceSquared(observer,e.Orb)>32*32) e.Effects&=~(Effect.Shot|Effect.Smash);
            if(Vector2.DistanceSquared(observer,e.Center)>32*32) e.Zone=Zone.None;
            if(Vector2.DistanceSquared(observer,e.End)>32*32) e.Effects&=~Effect.Beam;
            if(!e.Has(Effect.Beam) || Vector2.DistanceSquared(observer,e.Via)>32*32) e.Effects&=~Effect.Chain;
            writer.WriteValueSafe((byte)e.Type); writer.WriteValueSafe((byte)e.Zone);
            writer.WriteValueSafe((ushort)e.Effects);
            writer.WriteValueSafe(e.Energy); writer.WriteValueSafe(e.Charge); writer.WriteValueSafe(e.Shield);
            writer.WriteValueSafe((byte)(e.Skin | (e.Target<<2))); writer.WriteValueSafe(e.Stamina); writer.WriteValueSafe(e.Cooldowns);
            if(e.Has(Effect.Shot)) WritePoint(writer,e.Orb);
            if(e.Zone!=Zone.None) WritePoint(writer,e.Center);
            if(e.Has(Effect.Beam)) WritePoint(writer,e.End);
            if(e.Has(Effect.Chain)) WritePoint(writer,e.Via);
        }

        private static ElementView ReadElement(ref FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte type); reader.ReadValueSafe(out byte zone);
            reader.ReadValueSafe(out ushort effects);
            var e=new ElementView { Type=(Element)type, Zone=(Zone)zone, Effects=(Effect)effects };
            reader.ReadValueSafe(out e.Energy); reader.ReadValueSafe(out e.Charge); reader.ReadValueSafe(out e.Shield);
            reader.ReadValueSafe(out byte look); e.Skin=(byte)(look&3); e.Target=(byte)(look>>2); reader.ReadValueSafe(out e.Stamina); reader.ReadValueSafe(out e.Cooldowns);
            if(e.Has(Effect.Shot)) e.Orb=ReadPoint(ref reader);
            if(e.Zone!=Zone.None) e.Center=ReadPoint(ref reader);
            if(e.Has(Effect.Beam)) e.End=ReadPoint(ref reader);
            if(e.Has(Effect.Chain)) e.Via=ReadPoint(ref reader);
            return e;
        }

        private static FighterSnapshot ReadFighter(ref FastBufferReader reader)
        {
            reader.ReadValueSafe(out byte hero);
            reader.ReadValueSafe(out float height);
            reader.ReadValueSafe(out float speed);
            reader.ReadValueSafe(out byte jumps);
            reader.ReadValueSafe(out byte style);
            reader.ReadValueSafe(out byte chain);
            reader.ReadValueSafe(out byte sprint);
            reader.ReadValueSafe(out byte cue);
            reader.ReadValueSafe(out byte flags);
            reader.ReadValueSafe(out byte dodgeTicks);
            reader.ReadValueSafe(out byte stunTicks);
            reader.ReadValueSafe(out byte hitStyle);
            reader.ReadValueSafe(out int health);
            reader.ReadValueSafe(out int skill);
            reader.ReadValueSafe(out int mark);
            reader.ReadValueSafe(out int hits);
            reader.ReadValueSafe(out int cueTicks);
            return new FighterSnapshot
            {
                Hero = DuelRules.IsHero((Hero)hero) ? (Hero)hero : Hero.Gravity,
                Height = height, VerticalSpeed = speed, Jumps = jumps, Style = (StrikeStyle)(style&15), Profile=(StrikeStyle)(style>>4), Chain = chain, Sprinting = sprint == 1,
                Cue = (AttackCue)cue, Dodging = (flags & 1) != 0, HasBolt = (flags & 2) != 0, LastHitCombo = (byte)((flags >> 2) & 15), FollowUp = (Link)(flags >> 6),
                DodgeTicks = dodgeTicks, StunTicks = stunTicks, HitStyle = hitStyle,
                Health = health, SkillTicks = skill, MarkTicks = mark, HitsTaken = hits, CueTicks = cueTicks,
                Position = ReadPoint(ref reader), Aim = ReadPoint(ref reader),
                CuePoint = ReadPoint(ref reader), BoltPosition = ReadPoint(ref reader),
                MoveAck = ReadAck(ref reader), Element=ReadElement(ref reader)
            };
        }

        private static uint ReadAck(ref FastBufferReader reader)
        {
            reader.ReadValueSafe(out uint ack);
            return ack;
        }

        private static void WritePoint(FastBufferWriter writer, Vector2 point)
        {
            writer.WriteValueSafe(point.X);
            writer.WriteValueSafe(point.Y);
        }

        private static Vector2 ReadPoint(ref FastBufferReader reader)
        {
            reader.ReadValueSafe(out float x);
            reader.ReadValueSafe(out float y);
            return new Vector2(x, y);
        }
    }
}
