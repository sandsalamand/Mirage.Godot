// Writes and reads a field on a type the weaver cannot resolve at weave time
// (the dependency it was compiled against is replaced by one without the type).
namespace WeaverFixtures
{
    public partial class UsesDependency : Godot.Node
    {
        public int Touch(FixtureDep.Holder holder)
        {
            holder.value = 5;
            return holder.value;
        }
    }
}
