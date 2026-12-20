# facepunch.libevents
Easily dispatch events in your scene when stuff happens.

> **Copied into the game's code.** s&box removed library projects (the `Libraries/` folder and the Library Manager) in the 10 Dec 2026 update, so this library now compiles as part of the game instead of as its own project. It was `facepunch.libevents` 1.0.60139. The namespace is still `Sandbox.Events`, so existing `using`s and saved scenes keep working; don't rename it. Each file starts with `#nullable enable` because the library was written with nullable annotations and the game project has them turned off.

## Basics
Declare an event type implementing `IGameEvent` with all the properties you want to pass around.
```csharp
public record DamagedEvent(
    GameObject Attacker,
    GameObject Victim,
    int Damage ) : IGameEvent;
```
Implement `IGameEventHandler<T>` for your custom event type in a `Component`.
```csharp
public sealed class MyComponent : Component,
    IGameEventHandler<DamagedEvent>
{
    public void OnGameEvent( DamagedEvent eventArgs )
    {
        Log.Info( $"{eventArgs.Victim.Name} says \"Ouch!\"" );
    }
}
```
Dispatch the event on a `GameObject` or the `Scene`, which will notify any components in its descendants.
```csharp
GameObject.Dispatch( new DamagedEvent( attacker, victim, 50 ) );
```

## Invocation order
You can control the order that handlers are invoked using attributes on the handler method.
* `Early`: run this first
* `Late`: run this last
* `Before<T>`: run this before T's handler
* `After<T>`: run this after T's handler
```csharp
[Early, After<SomeOtherComponent>]
public void OnGameEvent( DamagedEvent eventArgs )
{
    Log.Info( $"{eventArgs.Victim.Name} says \"Ouch!\"" );
}
```
