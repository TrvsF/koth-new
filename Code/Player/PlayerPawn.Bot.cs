namespace KOTH;

/*
 * Bots are dummies with a brain. The BotController picks where to look & which way to go,
 * this feeds that into the same movement real players use
 */
public partial class PlayerPawn
{
	// only ever set on the host, see BotSystem
	public BotController BotController { get; set; }
	public bool IsBot => !IsProxy && BotController.IsValid();

	//////////////////////////////////////////////////////////////////////////////////

	// weapons read their buttons through these so bots can press them too
	public bool InputDown(string Action) => IsBot ? BotController.IsInputDown(Action) : Input.Down(Action);

	// NOTE : bots don't tell pressed & down apart, they only ever hold a button for as long as they need it
	public bool InputPressed(string Action) => IsBot ? BotController.IsInputDown(Action) : Input.Pressed(Action);

	//////////////////////////////////////////////////////////////////////////////////

	private void DoBotMovement()
	{
		// point our aim where the bot's looking, CameraTick does this for real players
		Boom.LocalPosition = Vector3.Zero;
		Boom.WorldRotation = EyeAngles.ToRotation();

		// the bot wants to go in a world direction, our movement wants it relative to where we're looking
		WishMove = IsFrozen ? Vector3.Zero : BotController.MoveDirection.WithZ(0) * EyeAngles.WithPitch(0f).ToRotation().Inverse;

		BuildWishVelocity();
		ApplyAcceleration();
		ApplyMovement();
	}
}
