using System;
using System.Collections.Generic;
using System.Globalization;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Riftbound
{
    /// <summary>
    /// Test-only internet conditions for gameplay messages: "-netsim delayMs,jitterMs,lossPercent" on the
    /// command line delays every outgoing message by delay ± jitter and drops that share of unreliable ones.
    /// Reliable messages are never dropped and keep their order, as on a real connection. Applied on each side,
    /// so two copies with "-netsim 60,15,3" behave like a ~120 ms round trip with 3 % loss each way.
    /// </summary>
    internal sealed class NetSimulator
    {
        private struct Pending
        {
            public float Due;
            public string Message;
            public ulong Target;
            public byte[] Bytes;
            public NetworkDelivery Delivery;
        }

        private readonly List<Pending> pending = new List<Pending>(256);
        private readonly System.Random random = new System.Random(7);
        private readonly float delay, jitter, loss;
        private float lastReliableDue;

        private NetSimulator(float delay, float jitter, float loss)
        {
            this.delay = delay;
            this.jitter = jitter;
            this.loss = loss;
        }

        public int Dropped { get; private set; }

        public static NetSimulator FromCommandLine()
        {
            var args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, "-netsim");
            if (i < 0 || i + 1 >= args.Length)
                return null;
            var parts = args[i + 1].Split(',');
            float Part(int n) => n < parts.Length && float.TryParse(parts[n], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
            Debug.Log($"[netsim] delay {Part(0)} ms, jitter {Part(1)} ms, loss {Part(2)} %");
            return new NetSimulator(Part(0) / 1000f, Part(1) / 1000f, Part(2) / 100f);
        }

        public void Enqueue(string message, ulong target, FastBufferWriter writer, NetworkDelivery delivery)
        {
            bool reliable = delivery == NetworkDelivery.Reliable || delivery == NetworkDelivery.ReliableSequenced ||
                            delivery == NetworkDelivery.ReliableFragmentedSequenced;
            if (!reliable && random.NextDouble() < loss)
            {
                Dropped++;
                return;
            }
            float due = Time.unscaledTime + delay + (float)(random.NextDouble() * 2 - 1) * jitter;
            if (reliable)
            {
                due = Mathf.Max(due, lastReliableDue);
                lastReliableDue = due;
            }
            pending.Add(new Pending { Due = due, Message = message, Target = target, Bytes = writer.ToArray(), Delivery = delivery });
        }

        public void Flush(NetworkManager network)
        {
            if (pending.Count == 0)
                return;
            if (!network.IsListening || network.CustomMessagingManager == null)
            {
                pending.Clear();
                return;
            }
            float now = Time.unscaledTime;
            for (int i = 0; i < pending.Count; i++)
            {
                var item = pending[i];
                if (item.Due > now)
                    continue;
                using (var writer = new FastBufferWriter(item.Bytes.Length, Allocator.Temp))
                {
                    writer.WriteBytesSafe(item.Bytes);
                    network.CustomMessagingManager.SendNamedMessage(item.Message, item.Target, writer, item.Delivery);
                }
                pending.RemoveAt(i--);
            }
        }

        public void Clear() => pending.Clear();
    }
}
