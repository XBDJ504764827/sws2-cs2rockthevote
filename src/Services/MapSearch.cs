using Sws2Cs2MapManager.Contracts;

namespace Sws2Cs2RockTheVote.Services;

internal static class MapSearch
{
    internal static MapInfo? ExactMatch(IReadOnlyList<MapInfo> maps, string requestedName)
    {
        return maps.FirstOrDefault(map =>
            map.Name.Equals(requestedName, StringComparison.OrdinalIgnoreCase)
            || map.Id.Equals(requestedName, StringComparison.OrdinalIgnoreCase)
            || map.Value.Equals(requestedName, StringComparison.OrdinalIgnoreCase));
    }

    internal static MapInfo[] NamePrefixMatches(IEnumerable<MapInfo> maps, string prefix) =>
        maps.Where(map => map.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
}
