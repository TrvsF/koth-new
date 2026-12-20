using Sandbox;
using Sandbox.Diagnostics;
using Sandbox.Events;

namespace KOTH;

/*
 * What a bot needs to know about the gun in its hands, worked out from the weapon
 * component so new weapons should (mostly) just work
 */
public enum EBotWeaponType
{
	Hitscan,
	Projectile,
	Sticky,
	Heal,
}

public struct FBotWeaponInfo
{
	public FBotWeaponInfo() { }

	public EBotWeaponType WeaponType { get; init; } = EBotWeaponType.Hitscan;
	public float PreferredRange { get; init; } = 500f;
	public float MaxRange { get; init; } = 2500f;
	public float AimTolerance { get; init; } = 4f; // degrees
	public float FireRate { get; init; } = 0f;

	public float ProjectileSpeed { get; init; } = 0f; // 0 for hitscan
	public float ProjectileUpSpeed { get; init; } = 0f;
	public float ProjectileGravity { get; init; } = 0f;
	public float MaxChargeTime { get; init; } = 0f;
	public bool IsExplosive { get; init; } = false;
}

//////////////////////////////////////////////////////////////////////////////////

/*
 * The brain of a bot, the BotSystem puts one of these on a bot's pawn when it spawns & it
 * only ever lives on the host. A few times a second it picks someone to fight & somewhere to
 * go, then every tick it steers, aims & holds buttons down for the pawn like a player would
 */
public sealed class BotController : Component,
	IGameEventHandler<DamageBroadcastEvent>
{
	public PlayerPawn Pawn { get; private set; }

	// what the pawn reads instead of real input, see PlayerPawn.Bot.cs
	public Vector3 MoveDirection { get; private set; }
	private bool IsAttack1Down = false;
	private bool IsAttack2Down = false;

	public bool IsInputDown(string Action)
	{
		if (string.Equals(Action, "attack1", StringComparison.OrdinalIgnoreCase))
		{
			return IsAttack1Down;
		}

		if (string.Equals(Action, "attack2", StringComparison.OrdinalIgnoreCase))
		{
			return IsAttack2Down;
		}

		return false;
	}

	//////////////////////////////////////////////////////////////////////////////////

	const float ThinkRate = 0.15f;

	const float AwarenessDistance = 320f; // we notice anyone this close, even behind us
	const float ViewCone = 0.3f; // dot product, roughly 145 degrees
	const float TargetMemoryTime = 4f;

	const float RepathRate = 1f;
	const float MinRepathRate = 0.25f;
	const float RepathGoalDistance = 64f;
	const float PathPointReachedDistance = 32f;
	const float GoalReachedDistance = 64f;
	const float JumpUpHeight = 20f;
	const float HuntRate = 5f;
	const float HuntRadius = 512f;

	const float StuckCheckRate = 0.5f;
	const float StuckDistance = 12f;
	const float CombatJumpChance = 0.35f; // per second

	const float LowHealthFactor = 0.4f;
	const float MaxHealthPickupDistance = 2000f;

	const float HealFollowDistance = 140f;
	const float HealBeamGrabDistance = 250f; // the hose looks 280 in front of us for someone to grab
	const float MaxHealTargetDistance = 1600f;

	const float AimSmoothing = 0.4f;
	const float MaxLeadTime = 1.5f;
	const float ExplosiveSafeDistance = 96f;
	const float StickyChargeFactor = 0.66f; // matches StickyWeaponComponent.SetProjectileVelocity
	const float MinLobPitch = -70f;
	const float MaxLobPitch = 70f;
	const float LobPitchStep = 2f;

	// skill goes from 0 (potato) to 1 (sweat), set on the BotSystem
	private float Skill => BotSystem.Instance.IsValid() ? BotSystem.Instance.BotSkill : 0.5f;
	private float ReactionTime => MathX.Lerp(0.7f, 0.15f, Skill);
	private float TurnSpeed => MathX.Lerp(270f, 720f, Skill); // degrees a second
	private float AimError => MathX.Lerp(70f, 12f, Skill); // how far off we aim at 1000 units

	//////////////////////////////////////////////////////////////////////////////////

	protected override void OnAwake()
	{
		base.OnAwake();

		Pawn = Components.Get<PlayerPawn>();
		Assert.NotNull(Pawn);

		Pawn.BotController = this;
	}

	protected override void OnStart()
	{
		base.OnStart();

		if (!Networking.IsHost)
		{
			return;
		}

		// players get their guns when their pawn starts, bots aren't locally controlled so get given them here
		var CharacterDefinition = Pawn.PlayerPawnDefinition.CharacterDefinition;
		Pawn.Inventory.Give(CharacterDefinition.SecondaryWeapon, false);
		Pawn.Inventory.Give(CharacterDefinition.PrimaryWeapon, true);

		// the host makes the other team's spawn solid for its own player (see GameMode), which
		// is our spawn if we're on that team so make sure we can still walk out of it
		Pawn.CharacterController.IgnoreLayers.Add($"{Pawn.Team}-spawn".ToLowerInvariant());

		// don't have every bot think on the same tick
		TimeSinceThink = Game.Random.Float(0f, ThinkRate);
		StrafeDirection = Game.Random.Float(0f, 1f) > 0.5f ? 1f : -1f;
		LastStuckCheckPosition = Pawn.WorldPosition;

		// everyone stands somewhere a bit different round the cart, close enough to push it
		GoalOffset = Vector3.Random.WithZ(0).Normal * Game.Random.Float(48f, 80f);
	}

	protected override void OnDestroy()
	{
		if (Pawn.IsValid() && Pawn.BotController == this)
		{
			Pawn.BotController = null;
		}

		base.OnDestroy();
	}

	private TimeSince TimeSinceThink = 0;
	protected override void OnFixedUpdate()
	{
		base.OnFixedUpdate();

		if (!Networking.IsHost || !Pawn.IsValid())
		{
			return;
		}

		if (!Pawn.IsAlive)
		{
			MoveDirection = Vector3.Zero;
			IsAttack1Down = false;
			IsAttack2Down = false;
			return; // NOTE : early return
		}

		if (TimeSinceThink > ThinkRate)
		{
			TimeSinceThink = 0;
			Think();
		}

		UpdateMovement();
		UpdateAim();
		UpdateAttack();
	}

	// the expensive stuff, only done a few times a second
	private void Think()
	{
		UpdateTarget();
		UpdateHealTarget();
		UpdateWeapon();
		UpdateGoal();

		ShouldDetonateStickies = IsEnemyNearOurStickies();
	}

	//////////////////////////////////////////////////////////////////////////////////
	// who are we fighting
	//////////////////////////////////////////////////////////////////////////////////

	private PlayerPawn TargetPawn;
	private bool CanSeeTarget = false;
	private Vector3 LastSeenTargetPosition;
	private TimeSince TimeSinceTargetSeen = 999;
	private TimeSince TimeSinceTargetAcquired = 0;

	private PlayerPawn LastAttacker;
	private TimeSince TimeSinceDamaged = 999;

	private static readonly string[] SeeThroughTags = ["player", "player_collider", "ragdoll", "projectile", "pickup"];

	private static bool IsFreeForAll => DamageManager.Instance.IsValid() && DamageManager.Instance.IgnoreTeams;
	private Vector3 EyePosition => Pawn.Boom.WorldPosition;

	private bool IsValidTarget(PlayerPawn OtherPawn)
	{
		if (!OtherPawn.IsValid() || OtherPawn == Pawn || !OtherPawn.IsAlive)
		{
			return false;
		}

		return IsFreeForAll || OtherPawn.Team != Pawn.Team;
	}

	// bots don't have eyes in the back of their heads, unless you're right on top of them or just shot them
	private bool IsAwareOf(PlayerPawn OtherPawn, float Distance)
	{
		if (Distance < AwarenessDistance || (OtherPawn == LastAttacker && TimeSinceDamaged < 2f))
		{
			return true;
		}

		var EyeForward = Pawn.EyeAngles.Forward.WithZ(0).Normal;
		var ToOther = (OtherPawn.WorldPosition - Pawn.WorldPosition).WithZ(0).Normal;

		return Vector3.Dot(EyeForward, ToOther) > ViewCone;
	}

	private bool CanSee(Vector3 Position)
	{
		var SightTrace = Scene.Trace.Ray(EyePosition, Position)
			.IgnoreGameObjectHierarchy(GameObject)
			.WithoutTags(SeeThroughTags)
			.Run();

		return !SightTrace.Hit;
	}

	private bool CanSee(PlayerPawn OtherPawn)
	{
		return CanSee(OtherPawn.CenterPosition) || CanSee(OtherPawn.Head.WorldPosition);
	}

	private void UpdateTarget()
	{
		CanSeeTarget = false;

		PlayerPawn BestTarget = null;
		float ShortestDistance = float.PositiveInfinity;

		foreach (var OtherPawn in Scene.GetAllComponents<PlayerPawn>())
		{
			if (!IsValidTarget(OtherPawn))
			{
				continue;
			}

			var Distance = OtherPawn.WorldPosition.Distance(Pawn.WorldPosition);

			// stick with who we're already fighting unless someone gets a lot closer
			var WeightedDistance = OtherPawn == TargetPawn ? Distance * 0.5f : Distance;
			if (WeightedDistance > ShortestDistance)
			{
				continue;
			}

			if (!IsAwareOf(OtherPawn, Distance) || !CanSee(OtherPawn))
			{
				continue;
			}

			ShortestDistance = WeightedDistance;
			BestTarget = OtherPawn;
		}

		if (BestTarget.IsValid())
		{
			if (BestTarget != TargetPawn)
			{
				TargetPawn = BestTarget;
				TimeSinceTargetAcquired = 0;
			}

			CanSeeTarget = true;
			TimeSinceTargetSeen = 0;
			LastSeenTargetPosition = TargetPawn.WorldPosition;
			return; // NOTE : early return
		}

		// forget about whoever we were chasing once they've been gone a while
		if (!IsValidTarget(TargetPawn) || TimeSinceTargetSeen > TargetMemoryTime)
		{
			TargetPawn = null;
		}
	}

	void IGameEventHandler<DamageBroadcastEvent>.OnGameEvent(DamageBroadcastEvent EventArgs)
	{
		var DamageTaken = EventArgs.DamageEvent;
		if (!Networking.IsHost || DamageTaken.AssumedVictimPlayerPawn != Pawn)
		{
			return;
		}

		var Attacker = DamageTaken.AssumedAttackerPlayerPawn;
		if (!IsValidTarget(Attacker))
		{
			return;
		}

		LastAttacker = Attacker;
		TimeSinceDamaged = 0;

		// if we're not busy turn round & go see who's shooting us
		if (!CanSeeTarget)
		{
			if (Attacker != TargetPawn)
			{
				TargetPawn = Attacker;
				TimeSinceTargetAcquired = 0;
			}

			LastSeenTargetPosition = Attacker.WorldPosition;
			TimeSinceTargetSeen = 0;
		}
	}

	private PlayerPawn GetClosestEnemy()
	{
		PlayerPawn ClosestEnemy = null;
		float ShortestDistance = float.PositiveInfinity;

		foreach (var OtherPawn in Scene.GetAllComponents<PlayerPawn>())
		{
			if (!IsValidTarget(OtherPawn))
			{
				continue;
			}

			var Distance = OtherPawn.WorldPosition.Distance(Pawn.WorldPosition);
			if (Distance > ShortestDistance)
			{
				continue;
			}

			ShortestDistance = Distance;
			ClosestEnemy = OtherPawn;
		}

		return ClosestEnemy;
	}

	//////////////////////////////////////////////////////////////////////////////////
	// who are we healing (medics only)
	//////////////////////////////////////////////////////////////////////////////////

	private PlayerPawn HealTargetPawn;

	private bool HasHealBeam => Pawn.Inventory.PlayerEquipment.Any(Weapon => Weapon.GetWeaponComponent() is HealBeamComponent);

	private void UpdateHealTarget()
	{
		// nobody's a friend in free for all
		if (IsFreeForAll || !HasHealBeam)
		{
			HealTargetPawn = null;
			return; // NOTE : early return
		}

		PlayerPawn BestHealTarget = null;
		float BestScore = float.PositiveInfinity;

		foreach (var OtherPawn in Scene.GetAllComponents<PlayerPawn>())
		{
			if (!OtherPawn.IsValid() || OtherPawn == Pawn || !OtherPawn.IsAlive || OtherPawn.Team != Pawn.Team)
			{
				continue;
			}

			var Distance = OtherPawn.WorldPosition.Distance(Pawn.WorldPosition);
			if (Distance > MaxHealTargetDistance)
			{
				continue;
			}

			// lower is better, hurt people first then real players & whoever we're already on
			var HealthFactor = (float)OtherPawn.Health / Math.Max(OtherPawn.MaxHealth, 1);
			var Score = Distance * Math.Max(HealthFactor, 0.1f);

			if (!OtherPawn.IsDummy)
			{
				Score *= 0.5f;
			}

			if (OtherPawn == HealTargetPawn)
			{
				Score *= 0.5f;
			}

			if (Score > BestScore)
			{
				continue;
			}

			BestScore = Score;
			BestHealTarget = OtherPawn;
		}

		HealTargetPawn = BestHealTarget;
	}

	//////////////////////////////////////////////////////////////////////////////////
	// what are we holding
	//////////////////////////////////////////////////////////////////////////////////

	private Equipment CurrentWeaponInfoEquipment;
	private FBotWeaponInfo CurrentWeaponInfo = new();

	private Equipment GetEquipment(EquipmentResource EquipmentResource)
	{
		if (EquipmentResource == null)
		{
			return null;
		}

		return Pawn.Inventory.PlayerEquipment.FirstOrDefault(Weapon => Weapon.Name == EquipmentResource.Name);
	}

	private void UpdateWeapon()
	{
		var CharacterDefinition = Pawn.PlayerPawnDefinition.CharacterDefinition;

		// bots stick to their primary, unless they're a medic with nobody to heal
		var WantedEquipment = GetEquipment(CharacterDefinition.PrimaryWeapon);
		if (WantedEquipment.IsValid() && WantedEquipment.GetWeaponComponent() is HealBeamComponent && !HealTargetPawn.IsValid())
		{
			WantedEquipment = GetEquipment(CharacterDefinition.SecondaryWeapon);
		}

		if (WantedEquipment.IsValid() && WantedEquipment != Pawn.CurrentEquipment)
		{
			Pawn.Inventory.Switch(WantedEquipment);
		}
	}

	// works out how to use whatever we've got out, only when it changes
	private FBotWeaponInfo GetWeaponInfo()
	{
		if (Pawn.CurrentEquipment != CurrentWeaponInfoEquipment)
		{
			CurrentWeaponInfoEquipment = Pawn.CurrentEquipment;
			CurrentWeaponInfo = CreateWeaponInfo(CurrentWeaponInfoEquipment.IsValid() ? CurrentWeaponInfoEquipment.GetWeaponComponent() : null);
		}

		return CurrentWeaponInfo;
	}

	private FBotWeaponInfo CreateWeaponInfo(InputWeaponComponent WeaponComponent)
	{
		if (!WeaponComponent.IsValid())
		{
			return new();
		}

		var FireRate = WeaponComponent.GetWeaponStats().FireRate;

		if (WeaponComponent is HealBeamComponent HealBeam)
		{
			return new()
			{
				WeaponType = EBotWeaponType.Heal,
				PreferredRange = HealFollowDistance,
				MaxRange = HealBeam.MaxHealDistance,
				AimTolerance = 15f,
				FireRate = FireRate,
			};
		}

		if (WeaponComponent is ProjectileWeaponComponent ProjectileWeapon)
		{
			var ProjectileGravity = GetProjectileGravity(ProjectileWeapon.ProjectilePrefab);
			var IsLobbed = ProjectileGravity > 0f;

			// needles are the only projectile that doesn't go bang
			var IsNeedle = ProjectileWeapon.ProjectilePrefab.IsValid() && ProjectileWeapon.ProjectilePrefab.GetComponent<Needle>().IsValid();

			return new()
			{
				WeaponType = ProjectileWeapon is StickyWeaponComponent ? EBotWeaponType.Sticky : EBotWeaponType.Projectile,
				PreferredRange = IsLobbed ? 450f : 550f,
				MaxRange = IsLobbed ? 1300f : 2000f,
				AimTolerance = IsLobbed ? 6f : 4f,
				FireRate = FireRate,
				ProjectileSpeed = ProjectileWeapon.ProjectileHorizontalSpeed,
				ProjectileUpSpeed = ProjectileWeapon.ProjectileVerticalSpeed,
				ProjectileGravity = ProjectileGravity,
				MaxChargeTime = ProjectileWeapon is StickyWeaponComponent StickyWeapon ? StickyWeapon.MaxChargeTime : 0f,
				IsExplosive = !IsNeedle,
			};
		}

		// shotguns want to be in your face
		if (WeaponComponent is HitscanWeaponComponent HitscanWeapon && HitscanWeapon.Sides >= 3)
		{
			return new()
			{
				PreferredRange = 200f,
				MaxRange = 900f,
				AimTolerance = 8f,
				FireRate = FireRate,
			};
		}

		return new()
		{
			FireRate = FireRate,
		};
	}

	private float GetProjectileGravity(GameObject ProjectilePrefab)
	{
		var ProjectileRigidbody = ProjectilePrefab.IsValid() ? ProjectilePrefab.GetComponent<Rigidbody>() : null;
		if (!ProjectileRigidbody.IsValid() || !ProjectileRigidbody.Gravity)
		{
			return 0f;
		}

		return -Scene.PhysicsWorld.Gravity.z * ProjectileRigidbody.GravityScale;
	}

	//////////////////////////////////////////////////////////////////////////////////
	// where are we going
	//////////////////////////////////////////////////////////////////////////////////

	private Vector3? GoalPosition;
	private Vector3 GoalOffset;
	private TimeSince TimeSinceGoalPicked = 0;
	private bool IsGoingForHealth = false;

	private static PayloadGamemode CurrentPayloadGamemode => GameMode.Instance?.StateMachine?.CurrentState?.Components.Get<PayloadGamemode>();

	private bool IsAtGoal()
	{
		return GoalPosition.HasValue && Pawn.WorldPosition.Distance(GoalPosition.Value) < GoalReachedDistance;
	}

	private void UpdateGoal()
	{
		IsGoingForHealth = false;

		// running low, go grab some health
		if (Pawn.Health < Pawn.MaxHealth * LowHealthFactor && GetClosestHealthPickup() is { } ClosestHealthPickup)
		{
			IsGoingForHealth = true;
			GoalPosition = ClosestHealthPickup.WorldPosition;
			return; // NOTE : early return
		}

		// medics go wherever their patient goes
		if (HealTargetPawn.IsValid())
		{
			GoalPosition = HealTargetPawn.WorldPosition;
			return; // NOTE : early return
		}

		// payload is all about the cart, attackers want to push it & defenders want to be stood in its way
		// NOTE : we still fight anyone that gets close (see UpdateMovement), we just don't go chasing them
		if (CurrentPayloadGamemode is { } PayloadGamemode && PayloadGamemode.PayloadCartComponent.IsValid())
		{
			GoalPosition = PayloadGamemode.PayloadCartComponent.WorldPosition + GoalOffset;
			return; // NOTE : early return
		}

		// chase down whoever we're fighting
		if (TargetPawn.IsValid())
		{
			GoalPosition = LastSeenTargetPosition;
			return; // NOTE : early return
		}

		// otherwise go hunting, every now & then pick somewhere near an enemy & head over
		if (!GoalPosition.HasValue || TimeSinceGoalPicked > HuntRate || IsAtGoal())
		{
			var HuntTarget = GetClosestEnemy();
			var HuntPosition = HuntTarget.IsValid() ? HuntTarget.WorldPosition : Pawn.WorldPosition;

			GoalPosition = Scene.NavMesh.GetRandomPoint(HuntPosition, HuntRadius) ?? HuntPosition;
			TimeSinceGoalPicked = 0;
		}
	}

	private HealthPickup GetClosestHealthPickup()
	{
		HealthPickup ClosestPickup = null;
		float ShortestDistance = MaxHealthPickupDistance;

		foreach (var Pickup in Scene.GetAllComponents<HealthPickup>())
		{
			if (!Pickup.IsAcitve)
			{
				continue;
			}

			var Distance = Pickup.WorldPosition.Distance(Pawn.WorldPosition);
			if (Distance > ShortestDistance)
			{
				continue;
			}

			ShortestDistance = Distance;
			ClosestPickup = Pickup;
		}

		return ClosestPickup;
	}

	//////////////////////////////////////////////////////////////////////////////////
	// how do we get there
	//////////////////////////////////////////////////////////////////////////////////

	private readonly List<Vector3> PathPoints = new();
	private int PathIndex = 0;
	private Vector3 PathGoal;
	private TimeSince TimeSincePathCalculated = 999;

	private void UpdatePath()
	{
		if (!GoalPosition.HasValue)
		{
			PathPoints.Clear();
			return; // NOTE : early return
		}

		var Goal = GoalPosition.Value;

		// keep the path we've got unless it's old or the goal's moved a fair bit
		var HasGoalMoved = Goal.Distance(PathGoal) > RepathGoalDistance;
		if (TimeSincePathCalculated < RepathRate && (!HasGoalMoved || TimeSincePathCalculated < MinRepathRate))
		{
			return; // NOTE : early return
		}

		TimeSincePathCalculated = 0;
		PathGoal = Goal;
		PathIndex = 0;
		PathPoints.Clear();

		// no navmesh (yet), we'll just walk straight at it
		if (!Scene.NavMesh.IsEnabled)
		{
			return; // NOTE : early return
		}

		var NavPath = Scene.NavMesh.CalculatePath(new() { Start = Pawn.WorldPosition, Target = Goal });
		if (!NavPath.IsValid)
		{
			return; // NOTE : early return
		}

		foreach (var PathPoint in NavPath.Points)
		{
			PathPoints.Add(PathPoint.Position);
		}
	}

	private bool HasReachedPoint(Vector3 Point)
	{
		var ToPoint = Point - Pawn.WorldPosition;
		return ToPoint.WithZ(0).Length < PathPointReachedDistance && Math.Abs(ToPoint.z) < 72f;
	}

	private Vector3 GetPathDirection()
	{
		if (!GoalPosition.HasValue)
		{
			return Vector3.Zero;
		}

		// no path, walk straight at it & hope for the best
		if (PathPoints.Count == 0)
		{
			var ToGoal = (GoalPosition.Value - Pawn.WorldPosition).WithZ(0);
			return ToGoal.Length < GoalReachedDistance * 0.5f ? Vector3.Zero : ToGoal.Normal;
		}

		// skip past any points we've already got to
		while (PathIndex < PathPoints.Count - 1 && HasReachedPoint(PathPoints[PathIndex]))
		{
			++PathIndex;
		}

		var NextPoint = PathPoints[PathIndex];
		if (PathIndex == PathPoints.Count - 1 && HasReachedPoint(NextPoint))
		{
			return Vector3.Zero; // we're there
		}

		var ToNextPoint = NextPoint - Pawn.WorldPosition;
		var Direction = ToNextPoint.WithZ(0).Normal;

		// the path goes up something we can't walk up or over a gap, so jump
		var IsLedgeAbove = ToNextPoint.z > JumpUpHeight && ToNextPoint.WithZ(0).Length < 128f;
		var IsGapAhead = ToNextPoint.z > -JumpUpHeight && !HasFloorAhead(Direction);
		if (IsLedgeAbove || IsGapAhead)
		{
			TryJump();
		}

		return Direction;
	}

	private bool HasFloorAhead(Vector3 Direction)
	{
		var Ahead = Pawn.WorldPosition + Direction * 48f;
		var FloorTrace = Scene.Trace.Ray(Ahead + Vector3.Up * 16f, Ahead + Vector3.Down * 64f)
			.IgnoreGameObjectHierarchy(GameObject)
			.WithoutTags(SeeThroughTags)
			.Run();

		return FloorTrace.Hit;
	}

	// nothing in the way & something to stand on
	private bool IsDirectionSafe(Vector3 Direction)
	{
		var Start = Pawn.WorldPosition;
		var WallTrace = Pawn.TraceBBox(Start, Start + Direction * 48f, Pawn.CharacterController.StepHeight);

		return !WallTrace.Hit && HasFloorAhead(Direction);
	}

	//////////////////////////////////////////////////////////////////////////////////
	// moving about
	//////////////////////////////////////////////////////////////////////////////////

	private float StrafeDirection = 1f;
	private TimeUntil TimeUntilStrafeChange = 0;
	private TimeSince TimeSinceJump = 0;

	private void UpdateMovement()
	{
		UpdatePath();

		var WeaponInfo = GetWeaponInfo();
		Vector3 Direction;

		// medics hang about whoever they're healing
		if (WeaponInfo.WeaponType == EBotWeaponType.Heal && HealTargetPawn.IsValid())
		{
			Direction = GetStrafeAroundDirection(HealTargetPawn.WorldPosition, WeaponInfo.PreferredRange);
		}
		// fight whoever we can see, unless we're legging it for health
		else if (CanSeeTarget && IsValidTarget(TargetPawn) && !IsGoingForHealth)
		{
			Direction = GetStrafeAroundDirection(TargetPawn.WorldPosition, WeaponInfo.PreferredRange);

			// hop about a bit, makes us harder to hit
			if (Game.Random.Float(0f, 1f) < CombatJumpChance * Time.Delta)
			{
				TryJump();
			}
		}
		else
		{
			Direction = GetPathDirection();
		}

		MoveDirection = AvoidGettingStuck(Direction);
	}

	// keeps us about the right distance from something, strafing about while we're there
	private Vector3 GetStrafeAroundDirection(Vector3 Position, float Range)
	{
		var ToPosition = (Position - Pawn.WorldPosition).WithZ(0);
		var Distance = ToPosition.Length;

		// too far away, follow the path to them
		if (Distance > Range * 1.5f)
		{
			return GetPathDirection();
		}

		if (TimeUntilStrafeChange <= 0)
		{
			StrafeDirection = -StrafeDirection;
			TimeUntilStrafeChange = Game.Random.Float(0.4f, 1.4f);
		}

		var Forward = ToPosition.Normal;
		var Right = Vector3.Cross(Forward, Vector3.Up).Normal;

		for (int Attempt = 0; Attempt < 2; ++Attempt)
		{
			var Direction = Right * StrafeDirection;

			// back off if they're too close, close in if they're getting away
			if (Distance < Range * 0.66f)
			{
				Direction -= Forward;
			}
			else if (Distance > Range)
			{
				Direction += Forward;
			}

			Direction = Direction.Normal;

			if (IsDirectionSafe(Direction))
			{
				return Direction;
			}

			// wall or a drop, try going the other way
			StrafeDirection = -StrafeDirection;
		}

		// nowhere safe to go, stand our ground
		return Vector3.Zero;
	}

	private void TryJump()
	{
		if (Pawn.IsFrozen || !Pawn.CharacterController.IsOnGround || TimeSinceJump < 0.5f)
		{
			return;
		}

		TimeSinceJump = 0;
		Pawn.Jump();
	}

	private Vector3 LastStuckCheckPosition;
	private TimeSince TimeSinceStuckCheck = 0;
	private int StuckCount = 0;
	private Vector3 UnstuckDirection;
	private TimeUntil TimeUntilUnstuck = 0;

	private Vector3 AvoidGettingStuck(Vector3 Direction)
	{
		// still wriggling free from last time
		if (TimeUntilUnstuck > 0)
		{
			return UnstuckDirection;
		}

		if (TimeSinceStuckCheck < StuckCheckRate)
		{
			return Direction;
		}

		var DistanceMoved = Pawn.WorldPosition.Distance(LastStuckCheckPosition);
		LastStuckCheckPosition = Pawn.WorldPosition;
		TimeSinceStuckCheck = 0;

		if (Direction.IsNearZeroLength || DistanceMoved > StuckDistance)
		{
			StuckCount = 0;
			return Direction;
		}

		// we want to go somewhere but we're not getting anywhere
		if (++StuckCount < 2)
		{
			return Direction;
		}

		// hop & shuffle off to the side for a bit, then work out a new way there
		TryJump();
		var Side = Game.Random.Float(0f, 1f) > 0.5f ? 1f : -1f;
		UnstuckDirection = (Vector3.Cross(Direction, Vector3.Up) * Side - Direction * 0.5f).Normal;
		TimeUntilUnstuck = 0.4f;
		TimeSincePathCalculated = RepathRate;

		// been stuck for ages, give up on going there
		if (StuckCount >= 6)
		{
			StuckCount = 0;
			GoalPosition = null;
		}

		return UnstuckDirection;
	}

	//////////////////////////////////////////////////////////////////////////////////
	// looking about
	//////////////////////////////////////////////////////////////////////////////////

	private Vector3 WantedAimDirection = Vector3.Forward;
	private Vector3 AimOffset;
	private TimeUntil TimeUntilAimOffsetChange = 0;

	private void UpdateAim()
	{
		WantedAimDirection = GetWantedAimDirection();
		if (WantedAimDirection.IsNearZeroLength)
		{
			return; // NOTE : early return
		}

		// ease towards where we want to look, but never turn faster than we're able to
		var WantedAngles = Rotation.LookAt(WantedAimDirection).Angles();
		var AngleDelta = (WantedAngles - Pawn.EyeAngles).Normal;
		var MaxTurn = TurnSpeed * Time.Delta;

		var Turn = new Angles(
			Math.Clamp(AngleDelta.pitch * AimSmoothing, -MaxTurn, MaxTurn),
			Math.Clamp(AngleDelta.yaw * AimSmoothing, -MaxTurn, MaxTurn),
			0f);

		var NewEyeAngles = Pawn.EyeAngles + Turn;
		Pawn.EyeAngles = NewEyeAngles.WithPitch(NewEyeAngles.pitch.Clamp(-89f, 89f)).WithRoll(0f);
	}

	private Vector3 GetWantedAimDirection()
	{
		var WeaponInfo = GetWeaponInfo();

		// medics keep their eyes on their patient
		if (WeaponInfo.WeaponType == EBotWeaponType.Heal && HealTargetPawn.IsValid())
		{
			return (HealTargetPawn.CenterPosition - EyePosition).Normal;
		}

		if (IsValidTarget(TargetPawn))
		{
			if (CanSeeTarget)
			{
				return GetAimDirection(TargetPawn, WeaponInfo);
			}

			// look where we last saw them
			return (LastSeenTargetPosition + Vector3.Up * 48f - EyePosition).Normal;
		}

		// look where we're going
		if (!MoveDirection.IsNearZeroLength)
		{
			return MoveDirection;
		}

		return Pawn.EyeAngles.WithPitch(0f).Forward;
	}

	// bots aren't perfect, aim a bit off & get better the longer we've been tracking someone
	private Vector3 GetAimOffset(float Distance)
	{
		if (TimeUntilAimOffsetChange <= 0)
		{
			AimOffset = Vector3.Random;
			TimeUntilAimOffsetChange = Game.Random.Float(0.4f, 1f);
		}

		var Settle = MathX.Lerp(1f, 0.35f, TimeSinceTargetAcquired / 2f);
		return AimOffset * AimError * (Distance / 1000f + 0.3f) * Settle;
	}

	private Vector3 GetAimDirection(PlayerPawn Target, FBotWeaponInfo WeaponInfo)
	{
		var Eye = EyePosition;

		// hitscan just points at them
		if (WeaponInfo.ProjectileSpeed <= 0f)
		{
			var AimPoint = Target.CenterPosition + Vector3.Up * 8f;
			return (AimPoint + GetAimOffset(Eye.Distance(AimPoint)) - Eye).Normal;
		}

		// explosives go for the floor by people's feet, everything else for the middle
		var TargetPoint = WeaponInfo.IsExplosive && Target.IsGrounded ? Target.WorldPosition + Vector3.Up * 4f : Target.CenterPosition;
		var TargetVelocity = Target.CharacterController.IsValid() ? Target.CharacterController.Velocity : Vector3.Zero;
		if (Target.IsGrounded)
		{
			TargetVelocity = TargetVelocity.WithZ(0);
		}

		// stickies fly faster the longer they're charged, so charge more the further away people are
		var ProjectileSpeed = WeaponInfo.ProjectileSpeed;
		if (WeaponInfo.WeaponType == EBotWeaponType.Sticky)
		{
			StickyChargeTime = GetStickyChargeTime(Eye, TargetPoint, WeaponInfo);
			ProjectileSpeed *= 1f + StickyChargeTime * StickyChargeFactor;
		}

		// lead them, work out where they'll be by the time it gets there
		var PredictedPoint = TargetPoint;
		for (int Iteration = 0; Iteration < 2; ++Iteration)
		{
			var FlightTime = GetFlightTime(Eye, PredictedPoint, ProjectileSpeed, WeaponInfo);
			PredictedPoint = TargetPoint + TargetVelocity * Math.Min(FlightTime, MaxLeadTime);
		}

		PredictedPoint += GetAimOffset(Eye.Distance(PredictedPoint));

		// lobbed things need throwing in an arc to land on them
		if (WeaponInfo.ProjectileGravity > 0f && GetLobDirection(Eye, PredictedPoint, ProjectileSpeed, WeaponInfo.ProjectileUpSpeed, WeaponInfo.ProjectileGravity, out _) is { } LobDirection)
		{
			return LobDirection;
		}

		return (PredictedPoint - Eye).Normal;
	}

	private float GetFlightTime(Vector3 Start, Vector3 End, float ProjectileSpeed, FBotWeaponInfo WeaponInfo)
	{
		if (WeaponInfo.ProjectileGravity > 0f && GetLobDirection(Start, End, ProjectileSpeed, WeaponInfo.ProjectileUpSpeed, WeaponInfo.ProjectileGravity, out var LobFlightTime).HasValue)
		{
			return LobFlightTime;
		}

		return Start.Distance(End) / ProjectileSpeed;
	}

	// finds the flattest arc that lands a lobbed projectile on a point, null if it can't reach
	private static Vector3? GetLobDirection(Vector3 Start, Vector3 End, float Speed, float UpSpeed, float Gravity, out float FlightTime)
	{
		FlightTime = 0f;

		var ToEnd = End - Start;
		var FlatDirection = ToEnd.WithZ(0).Normal;
		var FlatDistance = ToEnd.WithZ(0).Length;

		var LastPitch = MinLobPitch;
		var LastError = 0f;

		for (var Pitch = MinLobPitch; Pitch <= MaxLobPitch; Pitch += LobPitchStep)
		{
			var Radians = Pitch.DegreeToRadian();
			var HorizontalSpeed = Speed * MathF.Cos(Radians);
			var VerticalSpeed = Speed * MathF.Sin(Radians) + UpSpeed;

			// how far above (or below) the point we'd be once we've travelled far enough
			var TimeToPoint = FlatDistance / HorizontalSpeed;
			var Error = VerticalSpeed * TimeToPoint - 0.5f * Gravity * TimeToPoint * TimeToPoint - ToEnd.z;

			// the first pitch that gets high enough is the flattest arc, nudge it back to where it actually crossed
			if (Error >= 0f)
			{
				var HitPitch = Pitch == MinLobPitch ? Pitch : MathX.Lerp(LastPitch, Pitch, -LastError / (Error - LastError));
				var HitRadians = HitPitch.DegreeToRadian();

				FlightTime = FlatDistance / (Speed * MathF.Cos(HitRadians));
				return (FlatDirection * MathF.Cos(HitRadians) + Vector3.Up * MathF.Sin(HitRadians)).Normal;
			}

			LastPitch = Pitch;
			LastError = Error;
		}

		return null;
	}

	//////////////////////////////////////////////////////////////////////////////////
	// shooting
	//////////////////////////////////////////////////////////////////////////////////

	private bool IsChargingSticky = false;
	private float StickyChargeTime = 0f;
	private TimeSince TimeSinceStickyFired = 999;
	private bool ShouldDetonateStickies = false;

	private void UpdateAttack()
	{
		IsAttack1Down = false;
		IsAttack2Down = ShouldDetonateStickies;

		var WeaponComponent = Pawn.CurrentEquipment.IsValid() ? Pawn.CurrentEquipment.GetWeaponComponent() : null;
		if (!WeaponComponent.IsValid())
		{
			IsChargingSticky = false;
			return; // NOTE : early return
		}

		var WeaponInfo = GetWeaponInfo();

		if (WeaponComponent is HealBeamComponent HealBeam)
		{
			UpdateHealing(HealBeam, WeaponInfo);
		}
		else if (WeaponComponent is StickyWeaponComponent StickyWeapon)
		{
			UpdateStickies(StickyWeapon, WeaponInfo);
		}
		else
		{
			// everything else just holds the trigger down while we're on target
			IsAttack1Down = IsReadyToShoot(WeaponInfo);
		}
	}

	private bool IsAimingAt(Vector3 Direction, float Tolerance)
	{
		return Vector3.GetAngle(Pawn.EyeAngles.Forward, Direction) < Tolerance;
	}

	private bool IsReadyToShoot(FBotWeaponInfo WeaponInfo)
	{
		if (!CanSeeTarget || !IsValidTarget(TargetPawn))
		{
			return false;
		}

		// give people a moment to react before we open fire
		if (TimeSinceTargetAcquired < ReactionTime)
		{
			return false;
		}

		if (TargetPawn.WorldPosition.Distance(Pawn.WorldPosition) > WeaponInfo.MaxRange)
		{
			return false;
		}

		if (!IsAimingAt(WantedAimDirection, WeaponInfo.AimTolerance))
		{
			return false;
		}

		// don't blow ourselves up on a wall
		if (WeaponInfo.IsExplosive && IsAimBlocked(ExplosiveSafeDistance))
		{
			return false;
		}

		return true;
	}

	private bool IsAimBlocked(float Distance)
	{
		var AimTrace = Scene.Trace.Ray(Pawn.AimRay, Distance)
			.IgnoreGameObjectHierarchy(GameObject)
			.WithoutTags(SeeThroughTags)
			.Run();

		return AimTrace.Hit;
	}

	private void UpdateHealing(HealBeamComponent HealBeam, FBotWeaponInfo WeaponInfo)
	{
		if (!HealTargetPawn.IsValid())
		{
			return; // NOTE : early return
		}

		var Distance = HealTargetPawn.WorldPosition.Distance(Pawn.WorldPosition);

		// the hose grabs whoever's in front of us when it's turned on & sticks to them till it's let go
		IsAttack1Down = HealBeam.HealTarget.IsValid()
			? Distance < HealBeam.MaxHealDistance
			: Distance < HealBeamGrabDistance && IsAimingAt(WantedAimDirection, WeaponInfo.AimTolerance);

		// pop uber when things get hairy
		var IsEnemyClose = CanSeeTarget && IsValidTarget(TargetPawn) && TargetPawn.WorldPosition.Distance(Pawn.WorldPosition) < 800f;
		var IsInDanger = IsEnemyClose || Pawn.Health < Pawn.MaxHealth * LowHealthFactor;

		IsAttack2Down = HealBeam.HealTarget.IsValid() && HealBeam.Charge >= 100f && IsInDanger;
	}

	private void UpdateStickies(StickyWeaponComponent StickyWeapon, FBotWeaponInfo WeaponInfo)
	{
		if (!IsChargingSticky)
		{
			// start winding up a shot once we've got someone to lob it at
			if (IsReadyToShoot(WeaponInfo) && StickyWeapon.HasAmmo && TimeSinceStickyFired > WeaponInfo.FireRate)
			{
				IsChargingSticky = true;
			}
		}
		else if (StickyWeapon.WasInputDownLastTick && StickyWeapon.TimeSinceInputFirstDown >= StickyChargeTime)
		{
			// stickies fire when you let go
			IsChargingSticky = false;
			TimeSinceStickyFired = 0;
		}

		IsAttack1Down = IsChargingSticky;
	}

	// charge just enough to reach, a bit more the further away they are so it gets there quicker
	private float GetStickyChargeTime(Vector3 Start, Vector3 End, FBotWeaponInfo WeaponInfo)
	{
		var ChargeTime = Math.Clamp((Start.Distance(End) - 400f) / 800f, 0f, WeaponInfo.MaxChargeTime);

		while (ChargeTime < WeaponInfo.MaxChargeTime)
		{
			var Speed = WeaponInfo.ProjectileSpeed * (1f + ChargeTime * StickyChargeFactor);
			if (GetLobDirection(Start, End, Speed, WeaponInfo.ProjectileUpSpeed, WeaponInfo.ProjectileGravity, out _).HasValue)
			{
				return ChargeTime;
			}

			ChargeTime += 0.25f;
		}

		return WeaponInfo.MaxChargeTime;
	}

	// anyone close enough to one of our stickies to be worth setting them off?
	private bool IsEnemyNearOurStickies()
	{
		foreach (var PlacedSticky in Scene.GetAllComponents<Sticky>())
		{
			if (PlacedSticky.OwnerPlayerPawn != Pawn || PlacedSticky.AliveTime < PlacedSticky.MinDetTime)
			{
				continue;
			}

			var BlastRadius = PlacedSticky.ExplosionRadius * 0.8f;

			// not worth blowing ourselves up for
			if (PlacedSticky.WorldPosition.Distance(Pawn.WorldPosition) < BlastRadius * 0.5f)
			{
				continue;
			}

			foreach (var OtherPawn in Scene.GetAllComponents<PlayerPawn>())
			{
				if (IsValidTarget(OtherPawn) && OtherPawn.CenterPosition.Distance(PlacedSticky.WorldPosition) < BlastRadius)
				{
					return true;
				}
			}
		}

		return false;
	}
}
