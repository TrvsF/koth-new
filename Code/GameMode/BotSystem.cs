using Sandbox;
using Sandbox.Diagnostics;
using Sandbox.Events;
using System;
using System.Collections.Generic;

namespace KOTH;

/*
 * Looks after everyone in the game that isn't real. Dummies get spawned on dummy spawn points
 * for target practice & in multiplayer every empty spot gets filled with a bot, who gets kicked
 * when a real player turns up to take their place. Bots have their own PlayerState so the game
 * rules treat them like anyone else & get a BotController (their brain) every time they spawn
 */
public sealed class BotSystem : SingletonComponent<BotSystem>,
	IGameEventHandler<KillBroadcastEvent>,
	IGameEventHandler<PlayerSpawnedEvent>
{
	[Property] public GameObject DummyPrefab { get; private set; } = null;
	public Dictionary<TeamSpawnPoint, PlayerPawn> DummyPlayerPawns { get; private set; }

	//////////////////////////////////////////////////////////////////////////////////

	[Property, Group("Bots")] public bool FillWithBots { get; set; } = true;
	[Property, Group("Bots"), Range(0f, 1f)] public float BotSkill { get; set; } = 0.5f;

	// bots trickle in & out instead of all turning up on the same tick
	const float BotCountChangeDelay = 0.1f;

	// the weakest jumper can just about get up 56 units
	const float NavMeshMaxJumpHeight = 48f;
	const float NavMeshMaxJumpDistance = 160f;
	private static readonly string[] NavMeshExcludedTags = ["nonav", "player", "player_collider", "zone"];

	//////////////////////////////////////////////////////////////////////////////////

	protected override void OnStart()
	{
		base.OnStart();

		if (!Networking.IsHost)
		{
			return;
		}

		DummyPlayerPawns = new();

		foreach (var SpawnPoint in GameUtils.GetDummySpawns())
		{
			SpawnPlayerPawn(Connection.Host, "Dummy", SpawnPoint.RandomSpawn ? WorldUtil.GetRandomCharacter() : SpawnPoint.CharacterDefinition, SpawnPoint);
		}
	}

	protected override void OnFixedUpdate()
	{
		base.OnFixedUpdate();

		// NOTE : dummies & bots only live on the host
		if (!Networking.IsHost)
		{
			return;
		}

		foreach (var (SpawnPoint, Player) in DummyPlayerPawns)
		{
			if (!Player.IsValid() || !Player.IsAlive)
			{
				SpawnPlayerPawn(Connection.Host, "Dummy", SpawnPoint.RandomSpawn ? WorldUtil.GetRandomCharacter() : SpawnPoint.CharacterDefinition, SpawnPoint);
			}
		}

		UpdateBotCount();
	}

	private void SpawnPlayerPawn(Connection OwningConnection, string Name, CharacterDefinition CharacterDefinition, TeamSpawnPoint SpawnPoint)
	{
		Assert.True(Networking.IsHost);
		Assert.IsValid(SpawnPoint);

		var PlayerPawnClone = DummyPrefab.Clone(SpawnPoint.GameObject.WorldTransform);
		PlayerPawnClone.Network.SetOrphanedMode(NetworkOrphaned.Destroy);

		var SpawnPlayerPawnComponent = PlayerPawnClone.Components.Get<PlayerPawn>();
		Assert.NotNull(SpawnPlayerPawnComponent);

		FPlayerPawnDefinition PlayerPawnDefinition = new()
		{
			CharacterDefinition = CharacterDefinition,
			Name = Name,
			IsDummy = true,
			Team = SpawnPoint.Team,
		};

		SpawnPlayerPawnComponent.SetPlayerPawnDefinition(PlayerPawnDefinition);
		SpawnPlayerPawnComponent.IsJumper = SpawnPoint.Jumper;
		SpawnPlayerPawnComponent.IsWalker = SpawnPoint.Walker;

		if (!PlayerPawnClone.NetworkSpawn(OwningConnection))
		{
			PlayerPawnClone.Destroy();
			return;
		}

		DummyPlayerPawns[SpawnPoint] = SpawnPlayerPawnComponent;
	}

	void IGameEventHandler<KillBroadcastEvent>.OnGameEvent(KillBroadcastEvent EventArgs)
	{
	}

	//////////////////////////////////////////////////////////////////////////////////
	// bots
	//////////////////////////////////////////////////////////////////////////////////

	// bots are for filling up multiplayer games, singleplayer has dummies
	private bool ShouldFillWithBots()
	{
		if (!FillWithBots || !GameMode.Instance.IsValid() || !GameNetworkManager.Instance.IsValid())
		{
			return false;
		}

		return GameNetworkManager.Instance.NetworkMode == EGameNetworkMode.Multiplayer;
	}

	private TimeSince TimeSinceBotCountChanged = 0;
	private void UpdateBotCount()
	{
		Assert.True(Networking.IsHost);

		if (TimeSinceBotCountChanged < BotCountChangeDelay)
		{
			return;
		}

		var RealPlayerCount = GameNetworkManager.PlayerStates.Count(PlayerState => PlayerState.IsValid() && !PlayerState.IsBot);
		var BotCount = GameNetworkManager.PlayerStates.Count(PlayerState => PlayerState.IsValid() && PlayerState.IsBot);

		// bots take every spot a real player isn't in, once someone real has shown up to play with them
		var WantedBotCount = 0;
		if (ShouldFillWithBots() && RealPlayerCount > 0)
		{
			WantedBotCount = Math.Max(0, GameNetworkManager.Instance.MaxPlayers - RealPlayerCount);
		}

		if (BotCount < WantedBotCount)
		{
			AddBot();
			TimeSinceBotCountChanged = 0;
		}
		else if (BotCount > WantedBotCount)
		{
			RemoveBot();
			TimeSinceBotCountChanged = 0;
		}
	}

	private void AddBot()
	{
		Assert.True(Networking.IsHost);

		var PlayerStatePrefab = GameNetworkManager.Instance.PlayerStatePrefab;
		Assert.True(PlayerStatePrefab.IsValid(), "Could not spawn bot as no PlayerStatePrefab assigned to network manager");

		// first bot in builds the navmesh for everyone
		GenerateNavMesh();

		// bots pick a random class & go on the smallest team, same as a real player would
		var BotCharacterDefinition = WorldUtil.GetRandomCharacter();
		var BotTeam = GameMode.GetStarterTeam();
		var BotName = GetBotName(BotCharacterDefinition);

		var BotPlayerStateObject = PlayerStatePrefab.Clone();
		BotPlayerStateObject.Name = $"PlayerState:{BotName}";
		BotPlayerStateObject.Network.SetOrphanedMode(NetworkOrphaned.Destroy);
		BotPlayerStateObject.NetworkSpawn(Connection.Host);

		var BotPlayerState = BotPlayerStateObject.Components.Get<PlayerState>();
		if (!BotPlayerState.IsValid() || !BotPlayerState.InitializeBot(BotName, BotTeam))
		{
			Log.Warning($"failed to create bot {BotName}");
			BotPlayerStateObject.Destroy();
			return;
		}

		// the respawner will spawn them in from here, just like a player picking a class from the menu
		BotPlayerState.RequestCharacterDefinition(BotCharacterDefinition);
		GameNetworkManager.PlayerStates.Add(BotPlayerState);

		Log.Info($"added bot {BotName} to {BotTeam}");
	}

	private void RemoveBot()
	{
		Assert.True(Networking.IsHost);

		var Bots = GameNetworkManager.PlayerStates.Where(PlayerState => PlayerState.IsValid() && PlayerState.IsBot).ToList();
		if (Bots.Count == 0)
		{
			return;
		}

		// take one from whichever team's got the most players so things stay even
		var TCount = GameNetworkManager.PlayerStates.Count(PlayerState => PlayerState.IsValid() && PlayerState.Team == Team.Terrorist);
		var CTCount = GameNetworkManager.PlayerStates.Count(PlayerState => PlayerState.IsValid() && PlayerState.Team == Team.CounterTerrorist);
		var BiggestTeam = TCount >= CTCount ? Team.Terrorist : Team.CounterTerrorist;

		if (Bots.Any(Bot => Bot.Team == BiggestTeam))
		{
			Bots = Bots.Where(Bot => Bot.Team == BiggestTeam).ToList();
		}

		// prefer one that's dead so nobody sees them vanish
		var BotToRemove = Bots.FirstOrDefault(Bot => !Bot.PlayerPawn.IsValid() || !Bot.PlayerPawn.IsAlive) ?? Bots.Last();

		Log.Info($"removing bot {BotToRemove.SteamName} to make room");

		GameNetworkManager.PlayerStates.Remove(BotToRemove);

		if (BotToRemove.PlayerPawn.IsValid())
		{
			BotToRemove.PlayerPawn.GameObject.Root.Destroy();
		}

		BotToRemove.GameObject.Root.Destroy();

		RestartMgeRound();
	}

	// mge only keeps score for whoever was there when the round started, so when someone
	// real takes a bot's place start a fresh round for them
	private void RestartMgeRound()
	{
		if (GameMode.Instance?.StateMachine?.CurrentState is not { } CurrentState)
		{
			return;
		}

		if (CurrentState.Components.Get<MgeGamemode>().IsValid())
		{
			GameMode.Instance.StateMachine.Transition(CurrentState);
		}
	}

	private static string GetBotName(CharacterDefinition CharacterDefinition)
	{
		var BaseName = $"BOT {CharacterDefinition.CharacterName}";
		var BotName = BaseName;

		// stick a number on the end if we've already got one
		for (int Index = 2; GameNetworkManager.PlayerStates.Any(PlayerState => PlayerState.IsValid() && PlayerState.SteamName == BotName); ++Index)
		{
			BotName = $"{BaseName} {Index}";
		}

		return BotName;
	}

	void IGameEventHandler<PlayerSpawnedEvent>.OnGameEvent(PlayerSpawnedEvent EventArgs)
	{
		if (!Networking.IsHost)
		{
			return;
		}

		var SpawnedPlayerPawn = EventArgs.Player;
		if (!SpawnedPlayerPawn.IsValid() || SpawnedPlayerPawn.IsBot)
		{
			return;
		}

		var SpawnedPlayerState = GameUtils.GetPlayerState(SpawnedPlayerPawn.Id);
		if (!SpawnedPlayerState.IsValid() || !SpawnedPlayerState.IsBot)
		{
			return;
		}

		// give the bot a brain, it only lives on the host so don't network it
		var NewBotController = SpawnedPlayerPawn.Components.Create<BotController>();
		NewBotController.Flags |= ComponentFlags.NotNetworked | ComponentFlags.NotSaved;
	}

	//////////////////////////////////////////////////////////////////////////////////

	// bots need a navmesh to find their way about, build one if the scene doesn't have its own
	// NOTE : this only does anything the first time it's called, generating turns the navmesh on
	private void GenerateNavMesh()
	{
		Assert.True(Networking.IsHost);

		if (Scene.NavMesh.IsEnabled)
		{
			return; // NOTE : early return
		}

		// keep anything that moves out of it, bots walk through spawn doors when they're
		// open & just wait at them when they're not
		Scene.NavMesh.ExcludedBodies ??= new();
		foreach (var ExcludedTag in NavMeshExcludedTags)
		{
			Scene.NavMesh.ExcludedBodies.Add(ExcludedTag);
		}

		foreach (var SpawnDoor in Scene.GetAllComponents<SpawnDoor>())
		{
			SpawnDoor.GameObject.Tags.Add("nonav");
		}

		foreach (var PayloadCart in Scene.GetAllComponents<PayloadCart>())
		{
			PayloadCart.GameObject.Tags.Add("nonav");
		}

		// let bots drop off ledges & hop up small ones
		Scene.NavMesh.GenerateLinks = true;
		Scene.NavMesh.AgentMaxJumpHeight = NavMeshMaxJumpHeight;
		Scene.NavMesh.AgentMaxJumpDistance = NavMeshMaxJumpDistance;

		BuildNavMesh();
	}

	private async void BuildNavMesh()
	{
		if (!await Scene.NavMesh.Generate(Scene.PhysicsWorld))
		{
			Log.Warning($"{this} couldn't build all of the navmesh, bots might walk into a few walls");
		}
	}
}
