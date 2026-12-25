# Riftbound: Duel, multiplayer

LAN multiplayer for [Riftbound: Duel](https://github.com/Momadopo/riftbound-duel), made with Unity Netcode for
GameObjects and Unity Transport. It supports 2 to 4 PCs, in 1v1 or 2v2.

| File | What it does |
| --- | --- |
| `LanDuelSession.cs` | Hosting, joining and running a match |
| `DuelWire.cs` | The messages sent between PCs |
| `RoomLadder.cs` | Ranked results and Elo, kept on the host PC |
| `NetSimulator.cs` | Fake delay and lost data, for testing |
| `DuelNetTest.cs` | An automatic match between two copies of the game |

The host decides what really happens, 60 times a second, and sends the match state 30 times a second. Each
player's own movement is predicted on their PC and corrected when the host answers.

This code does not run alone. It uses the rules in
[riftbound-duel-core](https://github.com/Momadopo/riftbound-duel-core) and runs inside the main game.
