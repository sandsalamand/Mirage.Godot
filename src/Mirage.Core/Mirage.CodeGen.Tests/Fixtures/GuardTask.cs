// error=false guard on Task-returning methods: the early return must be a completed Task,
// not null (awaiting null throws NullReferenceException in the caller).
using System.Threading.Tasks;
using Mirage;

namespace WeaverFixtures
{
    public partial class TaskGuardBehaviour : NetworkBehaviour
    {
        [Server(error = false)] public Task ServerTask() { return Task.CompletedTask; }
        [Server(error = false)] public Task<int> ServerTaskInt() { return Task.FromResult(7); }
        [Server(error = false)] public async Task<string> ServerAsyncString() { await Task.Yield(); return "x"; }
        [Server(error = false)] public ValueTask<int> ServerValueTask() { return new ValueTask<int>(3); }
    }
}
