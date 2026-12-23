using System;
using Godot;

namespace Mirage
{
    /// <summary>
    /// Helper node created by <see cref="NetworkTickRunner"/>: one runs before every other node in the frame (process
    /// priorities <see cref="int.MinValue"/>), one after every other node (<see cref="int.MaxValue"/>).
    /// <para>In its own file so Godot registers it as a script class and calls its virtual methods.</para>
    /// </summary>
    public partial class NetworkTickPhase : Node
    {
        public Action OnProcess;
        public Action OnPhysicsProcess;

        public override void _Process(double delta) => OnProcess?.Invoke();
        public override void _PhysicsProcess(double delta) => OnPhysicsProcess?.Invoke();
    }
}
