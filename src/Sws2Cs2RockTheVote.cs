using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Commands;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.Plugins;
using Sws2Cs2MapManager.Contracts;
using Sws2Cs2Menus.Contracts;
using Sws2Cs2RockTheVote.Configuration;
using Sws2Cs2RockTheVote.Services;

namespace Sws2Cs2RockTheVote;

public partial class Sws2Cs2RockTheVote : BasePlugin
{
    private readonly object _sync = new();
    private readonly HashSet<int> _rtvVotes = [];
    private RockTheVoteSettings _settings = new();

    private ServiceProvider? _provider;
    private IDisposable? _settingsSubscription;
    private Guid _rtvCommand;
    private Guid _ydCommand;
    private CancellationTokenSource? _metadataShutdown;
    private WorkshopMapMetadataProvider? _metadataProvider;
    private IMenuService? _menus;
    private IMapManagerService? _mapManager;
    private MapInfo? _reservedMap;
    private MapBallot? _ballot;
    private DateTimeOffset _ballotDeadline;
    private CancellationTokenSource? _ballotTimer;
    private CancellationTokenSource? _ballotTicker;
    private bool _changePending;
    private bool _loaded;

    public Sws2Cs2RockTheVote(ISwiftlyCore core) : base(core)
    {
    }

    public override void Load(bool hotReload)
    {
        Core.Configuration
            .InitializeWithTemplate("config.jsonc", "config.template.jsonc")
            .Configure(builder => builder.AddJsonFile("config.jsonc", optional: false, reloadOnChange: true));

        var services = new ServiceCollection();
        services.AddSwiftly(Core)
            .AddOptionsWithValidateOnStart<RockTheVoteSettings>()
            .BindConfiguration("sws2-cs2rockthevote");

        _provider = services.BuildServiceProvider();
        var options = _provider.GetRequiredService<IOptionsMonitor<RockTheVoteSettings>>();
        _settings = options.CurrentValue;
        _settingsSubscription = options.OnChange(settings => Core.Scheduler.NextTick(() => ApplySettings(settings)));

        _metadataShutdown = new CancellationTokenSource();
        _metadataProvider = new WorkshopMapMetadataProvider(Core.Logger, _settings.WorkshopMetadata);
        _rtvCommand = Core.Command.RegisterCommand(
            "rtv",
            OnRtvCommand,
            registerRaw: true,
            permission: "",
            helpText: "Agree to change to the reserved map or start a map vote");
        _ydCommand = Core.Command.RegisterCommand(
            "yd",
            OnYdCommand,
            registerRaw: true,
            permission: "",
            helpText: "Reserve the next map");

        Core.Event.OnClientDisconnected += OnClientDisconnected;
        Core.Event.OnMapUnload += OnMapUnload;
        _loaded = true;
        Core.Logger.LogInformation("[sws2-cs2rockthevote] Plugin loaded (hotReload: {HotReload})", hotReload);
    }

    public override void UseSharedInterface(IInterfaceManager interfaceManager)
    {
        var nextMapManager = interfaceManager.TryGetSharedInterface<IMapManagerService>(IMapManagerService.InterfaceKey, out var maps)
            ? maps
            : null;
        if (!ReferenceEquals(_mapManager, nextMapManager))
        {
            CancelOwnedChange();
            ResetRtvVotes();
        }
        if (_mapManager is not null)
        {
            _mapManager.MapChangeProgressed -= OnMapChangeProgressed;
            _mapManager.MapChangeControlChanged -= OnMapChangeControlChanged;
        }

        var nextMenus = interfaceManager.TryGetSharedInterface<IMenuService>(MenuServiceConstants.InterfaceKey, out var menus)
            ? menus
            : null;
        if (!ReferenceEquals(_menus, nextMenus)) ResetRtvVotes();
        _menus = nextMenus;
        _mapManager = nextMapManager;

        if (_mapManager is not null)
        {
            _mapManager.MapChangeProgressed -= OnMapChangeProgressed;
            _mapManager.MapChangeControlChanged -= OnMapChangeControlChanged;
            _mapManager.MapChangeProgressed += OnMapChangeProgressed;
            _mapManager.MapChangeControlChanged += OnMapChangeControlChanged;
            _ = WarmWorkshopMetadataAsync(_mapManager.GetMaps());
        }
    }

    public override void Unload()
    {
        _loaded = false;
        Core.Command.UnregisterCommand(_rtvCommand);
        Core.Command.UnregisterCommand(_ydCommand);
        Core.Event.OnClientDisconnected -= OnClientDisconnected;
        Core.Event.OnMapUnload -= OnMapUnload;
        _settingsSubscription?.Dispose();
        _settingsSubscription = null;
        _metadataShutdown?.Cancel();
        _metadataShutdown?.Dispose();
        _metadataShutdown = null;
        _metadataProvider?.Dispose();
        _metadataProvider = null;
        if (_mapManager is not null)
        {
            CancelOwnedChange();
            _mapManager.MapChangeProgressed -= OnMapChangeProgressed;
            _mapManager.MapChangeControlChanged -= OnMapChangeControlChanged;
        }

        ResetRtvVotes();
        _mapManager = null;
        _menus = null;
        _provider?.Dispose();
        _provider = null;
    }

    private void ApplySettings(RockTheVoteSettings settings)
    {
        if (!_loaded) return;
        _settings = settings;
        if (!settings.Enabled)
        {
            CancelOwnedChange();
            ResetRtvVotes();
        }
        _metadataProvider?.ApplySettings(settings.WorkshopMetadata);
        Core.Logger.LogInformation("[sws2-cs2rockthevote] Configuration reloaded");
    }

    private async Task WarmWorkshopMetadataAsync(IReadOnlyList<MapInfo> maps)
    {
        try
        {
            if (_metadataProvider is not null && _metadataShutdown is not null)
            {
                await _metadataProvider.GetAsync(maps, _metadataShutdown.Token);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Core.Logger.LogWarning(exception, "[sws2-cs2rockthevote] Failed to warm Workshop map metadata");
        }
    }

    private void OnYdCommand(ICommandContext context)
    {
        if (!TryGetPlayer(context, out var player))
        {
            return;
        }

        if (!_settings.Enabled)
        {
            Reply(player, "rtv.disabled");
            return;
        }

        if (_mapManager is null)
        {
            Reply(player, "rtv.unavailable");
            return;
        }

        var maps = _mapManager.GetMaps();
        if (maps.Count == 0)
        {
            Reply(player, "rtv.no_maps");
            return;
        }

        var requestedName = string.Join(' ', context.Args).Trim();
        if (requestedName.Length > 0 && MapSearch.ExactMatch(maps, requestedName) is { } exact)
        {
            ReserveMap(player, exact);
            return;
        }

        if (requestedName.Length > 0)
        {
            var matches = MapSearch.NamePrefixMatches(maps, requestedName);
            if (matches.Length == 0)
            {
                Reply(player, "rtv.map_not_found", requestedName);
                return;
            }
            OpenMapMenu(player, matches, prefix: requestedName);
            return;
        }

        // The full picker also displays optional cached Workshop metadata.
        var metadata = _metadataProvider?.GetCached(maps)
            ?? new Dictionary<string, WorkshopMapMetadata>(StringComparer.Ordinal);
        OpenMapMenu(player, maps, metadata);
        _ = WarmWorkshopMetadataAsync(maps);
    }

    private void OpenMapMenu(
        IPlayer player,
        IReadOnlyList<MapInfo> maps,
        IReadOnlyDictionary<string, WorkshopMapMetadata>? metadata = null,
        string? prefix = null,
        Guid? ballotId = null,
        IReadOnlyDictionary<string, int>? voteCounts = null,
        int totalVotes = 0,
        int keepVotes = 0,
        int remainingSeconds = 0,
        bool replace = false)
    {
        var menus = _menus;
        if (menus is not { IsAvailable: true })
        {
            Reply(player, "rtv.menu_unavailable");
            return;
        }

        var isBallot = ballotId.HasValue;
        var localizer = Core.Translation.GetPlayerLocalizer(player);
        var layout = isBallot ? MenuLayout.MapVote
            : prefix is not null ? MenuLayout.MapPrefixPicker : MenuLayout.MapPicker;
        var title = prefix is not null
            ? localizer["rtv.reserve.matches", prefix, maps.Count]
            : localizer[isBallot ? "rtv.vote.title" : "rtv.reserve.title"];
        var builder = menus.CreateMenu(title)
            .Id(isBallot ? $"rtv.vote.{ballotId:N}.{player.PlayerID}" : $"rtv.reserve.{player.PlayerID}.{Guid.NewGuid():N}")
            .Layout(layout)
            .Comment(isBallot
                ? BallotHudText.FormatCountdown(remainingSeconds)
                : localizer["rtv.reserve.help"])
            .PageSize(layout == MenuLayout.MapPicker ? 4 : 5)
            .ShowBack(false)
            .ShowClose()
            .CloseOnSelect();

        if (ballotId is { } currentBallot)
        {
            builder.AddOption(option => option
                .Id(MenuServiceConstants.KeepCurrentMapOptionId)
                .Text(localizer["rtv.vote.keep"])
                .Comment(localizer["rtv.vote.keep_hint"])
                .Tag(new MapMenuOptionAppearance(null, null)
                {
                    VoteCount = keepVotes,
                    VotePercent = MapBallot.Percent(keepVotes, totalVotes)
                })
                .OnSelected(context => CastMapVote(context.Player, null, currentBallot)));
        }

        foreach (var map in maps)
        {
            var selectedMap = map;
            var details = metadata?.GetValueOrDefault(map.Value);
            var comment = layout != MenuLayout.MapPicker ? null : localizer["rtv.map_details",
                string.IsNullOrWhiteSpace(details?.Author) ? localizer["rtv.map_author_unknown"] : details.Author,
                details?.Title ?? selectedMap.Name];
            var appearance = new MapMenuOptionAppearance(selectedMap.CkzNubTier, selectedMap.CkzProTier,
                selectedMap.VnlNubTier, selectedMap.VnlProTier, selectedMap.Id);
            if (isBallot)
            {
                var voteCount = voteCounts is not null && voteCounts.TryGetValue(selectedMap.Id, out var count) ? count : 0;
                appearance = appearance with { VoteCount = voteCount, VotePercent = MapBallot.Percent(voteCount, totalVotes) };
            }
            builder.AddOption(option =>
            {
                option
                    .Id($"map-{selectedMap.Id}")
                    .Text(selectedMap.Name)
                    .Comment(comment)
                    .Image(details?.ImageUrl)
                    .Tag(appearance)
                    .OnSelected(context =>
                    {
                        if (ballotId is { } id) CastMapVote(context.Player, selectedMap, id);
                        else ReserveMap(context.Player, selectedMap);
                    });
            });
        }

        var definition = builder.Build();
        var result = replace ? menus.ReplaceCurrent(player, definition) : menus.Open(player, definition);
        if (result != MenuOpenResult.Opened)
        {
            Core.Logger.LogDebug("[sws2-cs2rockthevote] Could not open map menu for player {PlayerId}: {Result}", player.PlayerID, result);
            if (!replace)
            {
                Reply(player, "rtv.menu_open_failed");
            }
        }
    }

    private bool ReserveMap(IPlayer player, MapInfo requestedMap)
    {
        if (!_settings.Enabled)
        {
            Reply(player, "rtv.disabled");
            return false;
        }

        var map = _mapManager?.GetMaps().FirstOrDefault(candidate =>
            candidate.Id.Equals(requestedMap.Id, StringComparison.OrdinalIgnoreCase));
        if (map is null)
        {
            Reply(player, "rtv.map_not_found", requestedMap.Name);
            return false;
        }

        lock (_sync)
        {
            if (_changePending || _ballot is not null)
            {
                Reply(player, "rtv.change_underway");
                return false;
            }

            _reservedMap = map;
            _rtvVotes.Clear();
        }

        Broadcast("rtv.reserved", player.Name, map.Name);
        return true;
    }

    private void OnRtvCommand(ICommandContext context)
    {
        if (!TryGetPlayer(context, out var player))
        {
            return;
        }

        if (!_settings.Enabled)
        {
            Reply(player, "rtv.disabled");
            return;
        }

        var mapManager = _mapManager;
        if (mapManager is null)
        {
            Reply(player, "rtv.unavailable");
            return;
        }

        var changeState = mapManager.GetChangeState();
        if (changeState.IsPaused)
        {
            Reply(player, "rtv.map_changes_paused");
            return;
        }

        if (changeState.PendingMap is not null)
        {
            Reply(player, "rtv.change_underway");
            return;
        }

        var maps = mapManager.GetMaps();
        if (maps.Count == 0)
        {
            Reply(player, "rtv.no_maps");
            return;
        }

        var players = GetEligiblePlayers();
        if (players.Count == 0) return;

        MapBallot? activeBallot;
        lock (_sync) activeBallot = _ballot;
        if (activeBallot is not null)
        {
            OpenBallotMenu(player, activeBallot);
            return;
        }

        int votes;
        int requiredVotes;
        MapInfo? target;
        MapInfo[] candidates;
        bool reachedQuorum;
        lock (_sync)
        {
            if (_changePending)
            {
                Reply(player, "rtv.change_underway");
                return;
            }

            target = _reservedMap is null ? null : maps.FirstOrDefault(map =>
                map.Id.Equals(_reservedMap.Id, StringComparison.OrdinalIgnoreCase));
            if (_reservedMap is not null && target is null)
            {
                _reservedMap = null;
                _rtvVotes.Clear();
            }

            candidates = maps.Where(map => !IsCurrentMap(map, Core.Engine.GlobalVars.MapName.ToString(),
                Core.Engine.WorkshopId)).ToArray();
            if (target is null)
            {
                if (candidates.Length == 0)
                {
                    Reply(player, "rtv.no_next_map");
                    return;
                }
                if (_menus is not { IsAvailable: true })
                {
                    Reply(player, "rtv.menu_unavailable");
                    return;
                }
            }

            _rtvVotes.IntersectWith(players.Select(candidate => candidate.PlayerID));
            if (!_rtvVotes.Add(player.PlayerID))
            {
                Reply(player, "rtv.already_voted");
                return;
            }

            votes = _rtvVotes.Count;
            requiredVotes = RequiredRtvVotes(players.Count);
            reachedQuorum = votes >= requiredVotes;
            if (reachedQuorum) _changePending = true;
        }

        if (target is null) Broadcast("rtv.vote.request", player.Name, votes, requiredVotes);
        else Broadcast("rtv.approval", player.Name, target.Name, votes, requiredVotes);
        if (!reachedQuorum) return;

        if (target is null) StartMapVote(players, candidates);
        else ScheduleMapChange(target, Math.Clamp(_settings.ChangeDelaySeconds, 5, 30));
    }

    private void ScheduleMapChange(MapInfo target, int delay)
    {
        var result = _mapManager?.ScheduleChange(target.Id, delay, "rtv");
        if (result is null)
        {
            ResetRtvVotes();
            return;
        }
        if (result.Status is not (MapChangeRequestStatus.Scheduled or MapChangeRequestStatus.ChangeStarted
            or MapChangeRequestStatus.DownloadStarted or MapChangeRequestStatus.DownloadAlreadyPending))
        {
            if (result.Status == MapChangeRequestStatus.Paused) Broadcast("rtv.map_changes_paused");
            else if (result.Status == MapChangeRequestStatus.Busy) Broadcast("rtv.map_change_busy");
            else if (result.Status == MapChangeRequestStatus.MapNotFound) Broadcast("rtv.map_not_found", target.Name);
            // Other failures are reported through MapChangeProgressed.
            ResetRtvVotes();
        }
        else if (delay > 0)
        {
            Broadcast("rtv.quorum", target.Name, delay);
        }
    }

    private void StartMapVote(List<IPlayer> players, MapInfo[] maps)
    {
        var ballot = new MapBallot(players.Select(player => player.PlayerID), maps);
        var duration = Math.Clamp(_settings.MapVoteDurationSeconds, 5, 120);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(duration);
        lock (_sync)
        {
            _ballot = ballot;
            _changePending = false;
            _rtvVotes.Clear();
            _ballotDeadline = deadline;
            _ballotTimer = Core.Scheduler.DelayBySeconds(duration, () => FinishMapVote(ballot.Id, timedOut: true));
            _ballotTicker = Core.Scheduler.DelayAndRepeatBySeconds(1f, 1f, () => RefreshBallotMenus(ballot.Id));
        }
        Broadcast("rtv.vote.started", duration);
        foreach (var player in players) OpenBallotMenu(player, ballot);
    }

    private void OpenBallotMenu(IPlayer player, MapBallot ballot, bool replace = false)
    {
        MapInfo[] maps;
        Dictionary<string, int> counts;
        int totalVotes;
        int keepVotes;
        int remainingSeconds;
        lock (_sync)
        {
            if (_ballot?.Id != ballot.Id) return;
            if (!ballot.CanVote(player.PlayerID))
            {
                if (!replace) Reply(player, "rtv.vote.cannot_vote");
                return;
            }
            maps = ballot.Maps.ToArray();
            counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var map in maps) counts[map.Id] = ballot.GetVoteCount(map.Id);
            totalVotes = ballot.VoteCount;
            keepVotes = ballot.GetVoteCount(null);
            remainingSeconds = BallotHudText.RemainingSeconds(_ballotDeadline, DateTimeOffset.UtcNow);
        }
        OpenMapMenu(player, maps, ballotId: ballot.Id, voteCounts: counts, totalVotes: totalVotes,
            keepVotes: keepVotes, remainingSeconds: remainingSeconds, replace: replace);
    }

    private void RefreshBallotMenus(Guid ballotId, int? skipPlayerId = null)
    {
        var menus = _menus;
        if (!_loaded || menus is not { IsAvailable: true }) return;
        MapBallot? ballot;
        lock (_sync)
        {
            if (_ballot?.Id != ballotId) return;
            ballot = _ballot;
        }
        var prefix = $"rtv.vote.{ballotId:N}.";
        foreach (var player in GetEligiblePlayers())
        {
            if (player.PlayerID == skipPlayerId) continue;
            if (menus.GetCurrentMenu(player)?.Id.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
            OpenBallotMenu(player, ballot, replace: true);
        }
    }

    private void CastMapVote(IPlayer player, MapInfo? map, Guid ballotId)
    {
        if (!_loaded || !_settings.Enabled || !player.IsValid || player.IsFakeClient) return;
        var state = _mapManager?.GetChangeState();
        if (state is null || state.IsPaused || state.PendingMap is not null)
        {
            ResetRtvVotes();
            return;
        }
        int votes;
        int players;
        lock (_sync)
        {
            if (_ballot is not { } ballot || ballot.Id != ballotId || !ballot.TryVote(player.PlayerID, map?.Id)) return;
            votes = ballot.VoteCount;
            players = ballot.PlayerCount;
        }
        Reply(player, "rtv.vote.selected", map?.Name ?? Core.Translation.GetPlayerLocalizer(player)["rtv.vote.keep"]);
        if (votes < players) RefreshBallotMenus(ballotId, player.PlayerID);
        FinishMapVote(ballotId);
    }

    private void FinishMapVote(Guid ballotId, bool timedOut = false)
    {
        BallotChoice? winner;
        lock (_sync)
        {
            if (_ballot is not { } ballot || ballot.Id != ballotId || (!timedOut && !ballot.IsComplete)) return;
            winner = ballot.SelectWinner(Random.Shared);
            _ballot = null;
            StopBallotTimersLocked();
            _rtvVotes.Clear();
            _changePending = winner?.Map is not null;
        }
        CloseBallotMenus(ballotId);
        if (winner is null)
        {
            Broadcast("rtv.vote.no_votes");
            return;
        }
        if (winner.Value.Map is not { } target)
        {
            Broadcast("rtv.vote.kept");
            return;
        }
        Broadcast("rtv.vote.result", target.Name);
        ScheduleMapChange(target, 0);
    }

    private void StopBallotTimersLocked()
    {
        _ballotTimer?.Cancel();
        _ballotTimer?.Dispose();
        _ballotTimer = null;
        _ballotTicker?.Cancel();
        _ballotTicker?.Dispose();
        _ballotTicker = null;
        _ballotDeadline = default;
    }

    private void CloseBallotMenus(Guid ballotId)
    {
        var menus = _menus;
        if (menus is null) return;
        var prefix = $"rtv.vote.{ballotId:N}.";
        foreach (var player in GetEligiblePlayers())
        {
            if (menus.GetCurrentMenu(player)?.Id.StartsWith(prefix, StringComparison.Ordinal) == true)
                menus.Close(player);
        }
    }

    private void CancelOwnedChange()
    {
        if (_mapManager?.GetChangeState().Source == "rtv") _mapManager.CancelPendingChange();
    }

    private void ResetRtvVotes()
    {
        Guid? ballotId;
        lock (_sync)
        {
            ballotId = _ballot?.Id;
            _ballot = null;
            StopBallotTimersLocked();
            _changePending = false;
            _rtvVotes.Clear();
        }
        if (ballotId is { } id) CloseBallotMenus(id);
    }

    private void OnMapChangeControlChanged(object? sender, EventArgs args) => ResetRtvVotes();

    private void OnMapChangeProgressed(object? sender, MapChangeProgressEventArgs args)
    {
        (string? Key, string? Value) message = args.Progress switch
        {
            MapChangeProgress.DownloadStarted => ("rtv.download_started", args.Map.Name),
            MapChangeProgress.ChangeIssued => ("rtv.change_started", args.Map.Name),
            MapChangeProgress.Failed => ("rtv.map_change_failed", args.Error ?? args.Map.Name),
            _ => (null, null)
        };

        if (args.Progress is MapChangeProgress.Failed or MapChangeProgress.Cancelled
            || (_ballot is not null && _mapManager?.GetChangeState().PendingMap is not null))
        {
            ResetRtvVotes();
        }

        if (message.Key is not null)
        {
            Broadcast(message.Key, message.Value ?? string.Empty);
        }
    }

    private void OnClientDisconnected(IOnClientDisconnectedEvent @event)
    {
        Guid? ballotId;
        var disconnectedPlayerId = @event.PlayerId;
        lock (_sync)
        {
            _rtvVotes.Remove(disconnectedPlayerId);
            _ballot?.RemovePlayer(disconnectedPlayerId);
            ballotId = _ballot?.Id;
        }
        if (ballotId is { } id)
        {
            Core.Scheduler.NextTick(() =>
            {
                RefreshBallotMenus(id, disconnectedPlayerId);
                FinishMapVote(id);
            });
        }
    }

    private void OnMapUnload(IOnMapUnloadEvent @event)
    {
        ResetRtvVotes();
        lock (_sync) _reservedMap = null;
    }

    private List<IPlayer> GetEligiblePlayers()
    {
        return Core.PlayerManager.GetAllValidPlayers()
            .Where(player => !player.IsFakeClient)
            .ToList();
    }

    private int RequiredRtvVotes(int players)
    {
        return players switch
        {
            <= 1 => 1,
            2 => 2,
            3 => 2,
            _ => (int)Math.Ceiling(players * 0.8)
        };
    }

    private static bool IsCurrentMap(MapInfo map, string currentMapName, string currentWorkshopId)
    {
        return map.Kind == MapKind.Workshop
            ? map.Value.Equals(currentWorkshopId, StringComparison.OrdinalIgnoreCase)
            : map.Value.Equals(currentMapName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetPlayer(ICommandContext context, out IPlayer player)
    {
        if (context.IsSentByPlayer && context.Sender is { IsValid: true, IsFakeClient: false } sender)
        {
            player = sender;
            return true;
        }

        player = null!;
        context.Reply("This command can only be used by a player.");
        return false;
    }

    private void Reply(IPlayer player, string key, params object[] args)
    {
        var localizer = Core.Translation.GetPlayerLocalizer(player);
        var message = args.Length == 0 ? localizer[key] : localizer[key, args];
        player.SendChat($"{localizer["rtv.prefix"]} {message}");
    }

    private void Broadcast(string key, params object[] args)
    {
        foreach (var player in GetEligiblePlayers())
        {
            Reply(player, key, args);
        }
    }
}
