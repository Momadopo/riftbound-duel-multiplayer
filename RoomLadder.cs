using System;
using System.Collections.Generic;
using UnityEngine;

namespace Riftbound
{
    // Friendly ranked rooms. The host owns the table and clients identify their installation.
    [Serializable]
    internal sealed class RoomLadder
    {
        [Serializable] private sealed class Entry
        {
            public int id, rating = 1000;
        }
        [SerializeField] private List<Entry> table = new List<Entry>();
        private readonly int[] ids = new int[4];
        private const string Key = "rift.room.elo";
        public static int Profile
        {
            get
            {
                int id = PlayerPrefs.GetInt("rift.player");
                if (id >= 100000 && id <= 999999) return id;
                id = UnityEngine.Random.Range(100000,1000000);
                PlayerPrefs.SetInt("rift.player",id);
                PlayerPrefs.Save();
                return id;
            }
        }
        public void Open()
        {
            Array.Clear(ids,0,4);
            ids[0] = Profile;
            table.Clear();
            JsonUtility.FromJsonOverwrite(PlayerPrefs.GetString(Key,"{}"),this);
        }
        public void Join(int seat, int id)
        {
            ids[seat]=0;
            while(id<100000 || id>999999 || Array.IndexOf(ids,id)>=0)
                id=UnityEngine.Random.Range(100000,1000000);
            ids[seat]=id;
        }
        public void Record(DuelSnapshot state)
        {
            Entry[] players = new Entry[state.Count];
            int difference=0;
            for(int i=0;i<state.Count;i++)
            {
                var player=table.Find(e=>e.id==ids[i]);
                if(player==null) { player=new Entry { id=ids[i] }; table.Add(player); }
                players[i]=player;
                difference+=(i%2==0 ? -1 : 1)*player.rating;
            }
            float expected=1f/(1f+Mathf.Pow(10,difference/(200f*state.Count)));
            float actual=state.Outcome==DuelOutcome.Draw?0.5f:state.Outcome==DuelOutcome.PlayerOne?1:0;
            int delta=Mathf.RoundToInt(32*(actual-expected));
            for(int i=0;i<state.Count;i++)
                players[i].rating=Math.Max(0,players[i].rating+(i%2==0?delta:-delta));
            table.Sort((a,b)=>b.rating.CompareTo(a.rating));
            PlayerPrefs.SetString(Key,JsonUtility.ToJson(this));
            PlayerPrefs.Save();
        }
        public int[] Results(int seat)
        {
            var scores=new int[12];
            scores[0]=ids[seat];
            scores[1]=table.Find(e=>e.id==ids[seat])?.rating??1000;
            for(int i=0;i<Math.Min(5,table.Count);i++)
            {
                scores[2+i*2]=table[i].id;
                scores[3+i*2]=table[i].rating;
            }
            return scores;
        }
    }
}
