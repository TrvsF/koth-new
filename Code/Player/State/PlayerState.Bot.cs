using Sandbox;
using Sandbox.Diagnostics;

namespace KOTH;

/*
 * Bots get a player state like a real player so spawning, teams & scores all treat them
 * the same. They don't have a connection though, the BotSystem makes & kicks them
 */
public partial class PlayerState
{
	[Sync(SyncFlags.FromHost)] public bool IsBot { get; private set; } = false;

	public bool InitializeBot(string NameIn, Team TeamIn)
	{
		Assert.True(Networking.IsHost);

		IsBot = true;
		SteamName = NameIn;
		PingString = "BOT";
		Team = TeamIn;

		return true;
	}
}
