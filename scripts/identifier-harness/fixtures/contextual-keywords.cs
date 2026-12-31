namespace Fixture.Contextual;

public record Recorded(int Value);

public sealed class ContextualWords {
    public async Task<int> ComputeAsync(int input) {
        var value = await Task.FromResult(input);
        var get = value;
        var set = get + 1;
        var init = set;
        var record = init;
        var yield = record;
        var required = yield;
        Action<string> join = async item => { _ = item; };
        IEnumerable<int> Values() {
            yield return required;
        }
        return join is not null ? required : 0;
    }
}
