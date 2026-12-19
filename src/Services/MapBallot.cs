using Sws2Cs2MapManager.Contracts;

namespace Sws2Cs2RockTheVote.Services;

/// <summary>A vote to stay has no target map. A missing choice means nobody voted.</summary>
internal readonly record struct BallotChoice(MapInfo? Map);

/// <summary>A single electorate and catalog snapshot; callers serialize access on the game thread.</summary>
internal sealed class MapBallot(IEnumerable<int> players, IEnumerable<MapInfo> maps)
{
    private readonly HashSet<int> _players = players.ToHashSet();
    private readonly Dictionary<string, MapInfo> _maps = maps.ToDictionary(map => map.Id, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, BallotChoice> _votes = [];

    public Guid Id { get; } = Guid.NewGuid();
    public IReadOnlyCollection<MapInfo> Maps => _maps.Values;
    public int PlayerCount => _players.Count;
    public int VoteCount => _votes.Count;
    public bool IsComplete => VoteCount == PlayerCount;
    public bool CanVote(int playerId) => _players.Contains(playerId) && !_votes.ContainsKey(playerId);

    // A null map ID is the explicit keep-current choice, separate from every catalog ID.
    public int GetVoteCount(string? mapId) =>
        _votes.Values.Count(choice => string.Equals(choice.Map?.Id, mapId, StringComparison.OrdinalIgnoreCase));

    public int GetVotePercent(string? mapId) => Percent(GetVoteCount(mapId), VoteCount);

    public static int Percent(int count, int total) => total == 0
        ? 0
        : (int)Math.Round(count * 100.0 / total, MidpointRounding.AwayFromZero);

    public bool TryVote(int playerId, string? mapId)
    {
        if (!CanVote(playerId)) return false;
        MapInfo? map = null;
        if (mapId is not null && !_maps.TryGetValue(mapId, out map)) return false;
        return _votes.TryAdd(playerId, new BallotChoice(map));
    }

    public void RemovePlayer(int playerId)
    {
        _players.Remove(playerId);
        _votes.Remove(playerId);
    }

    public BallotChoice? SelectWinner(Random random)
    {
        if (_votes.Count == 0) return null;
        var counts = _votes.Values.GroupBy(choice => choice).ToArray();
        var highest = counts.Max(group => group.Count());
        var leaders = counts.Where(group => group.Count() == highest).Select(group => group.Key).ToArray();
        return leaders[random.Next(leaders.Length)];
    }
}
