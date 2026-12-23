using Godot;

/// <summary>
/// A mob that the server spawns (<see cref="MobSpawner"/>) and moves. Clients see it through its NetworkTransform.
/// <para>
/// The server frees it once it has left the ground or has lived <see cref="LifetimeSeconds"/>. Freeing a spawned object
/// on the server destroys it on every client. A client's copy never frees itself: that would only stop and forget its
/// copy, and the server's updates for it would keep arriving.
/// </para>
/// </summary>
public partial class Mob : CharacterBody3D
{
    [Export] public int MinSpeed { get; set; } = 10;
    [Export] public int MaxSpeed { get; set; } = 18;
    /// <summary>The server frees the mob this long after spawning it, even if it is stuck against a player or another mob.</summary>
    [Export] public float LifetimeSeconds { get; set; } = 10;
    /// <summary>The server frees the mob once it is this far from the center on X or Z. The ground reaches 30.</summary>
    [Export] public float MaxDistance { get; set; } = 35;

    /// <summary>Set by <see cref="Initialize"/>, which only MobSpawner calls, on the server.</summary>
    private bool _isServerCopy;
    private double _age;

    public void Initialize(Vector3 startPosition, Vector3 playerPosition)
    {
        LookAtFromPosition(startPosition, playerPosition, Vector3.Up);
        RotateY((float)GD.RandRange(-Mathf.Pi / 4.0, Mathf.Pi / 4.0));

        var vel = Vector3.Forward * GD.RandRange(MinSpeed, MaxSpeed);
        // convert to local space
        Velocity = vel.Rotated(Vector3.Up, Rotation.Y);
        _isServerCopy = true;
    }

    public override void _PhysicsProcess(double delta)
    {
        MoveAndSlide();

        if (!_isServerCopy || IsQueuedForDeletion())
            return;

        _age += delta;
        var position = Position;
        if (_age > LifetimeSeconds || Mathf.Abs(position.X) > MaxDistance || Mathf.Abs(position.Z) > MaxDistance)
            QueueFree();
    }
}
