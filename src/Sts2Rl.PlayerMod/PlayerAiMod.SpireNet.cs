using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireHost.Obs.Schema;
using Sts2Rl.Inference;
using Sts2Rl.Inference.SpireNet;

namespace Sts2AiAutoPlay;

public static partial class PlayerAiMod
{
    private sealed record SkippedCardReward(SkippedPack Pack, List<CardCreationResult> Cards);

    private static readonly SpireNetCycleGuard SpireCycleGuard = new();
    private static SpireNetModel? _maskModel;
    private static TrainingMasks? _masks;
    private static ulong _maskHash;
    private static int _maskDispatches;
    private static int[] _maskBans = Array.Empty<int>();
    private static readonly SpireNetPredictionCache SpirePredictionCache = new();
    private static readonly ShopPotionPurchaseTracker ShopPotionTracker = new();
    private static readonly Dictionary<CardReward, SkippedCardReward> SkippedCardRewards = new();
    private static ulong _skippedPacksCheckedAt;
    private static ulong _shopState, _shopLeftWithoutRemoval;

    private static FrameSource? _spireFrameSource;
    private static Scanner? _spireScanner;
    private static SpireNetModel? _activeSnm;
    private static string _activeSnmKey = string.Empty;
    private static string _activeSnmTag = string.Empty;
    private static bool _noModelForCharacter;
    private static string _snmLoadError = string.Empty;
    private static string _unsupportedRouteKey = string.Empty;
    private const long ShownCardsMs = 1200, StuckMs = 15_000;
    private static string _lastWaitNote = string.Empty;
    private static ulong _shownCards;
    private static long _shownCardsSinceMs;
    private static readonly Dictionary<string, CardModel?> UnknownCardModels = new(StringComparer.Ordinal);
    private static readonly NeutralEvaluation Neutral = new();
    private static bool _spireHooksInstalled;
    private static int _spireStepId;
    private static ulong _lastSpireDispatchedHash;
    private static int _lastSpireDispatchedAction = -1;
    private static long _lastSpireDispatchedAtMs;
    private static CardReward? _lastViewedCardReward;
    private static List<CardCreationResult>? _lastViewedCardRewardCards;

    private static void InitSpireNetSubsystem(ModStorage storage)
    {
        try
        {
            string? spireVocabJson = storage.ReadModFolderText(SharedModContract.VocabAssetPath);
            if (string.IsNullOrWhiteSpace(spireVocabJson))
            {
                return;
            }

            string? engLocJson = storage.ReadModFolderText(SharedModContract.EnglishLocalizationAssetPath);

            // Resolve catalog hash from any bundled .snm header without eagerly unpacking a full model on startup.
            int catalogHash = SharedModContract.DefaultCatalogHash;
            int initialResetFlags = FrameSource.ResetFlags;
            if (TryPeekAnyBundledSnmHeader(storage, out int headerCatalogHash, out int headerResetFlags))
            {
                catalogHash = headerCatalogHash;
                initialResetFlags = headerResetFlags;
            }

            if (!_spireHooksInstalled)
            {
                SpireAdvisor.SpireObsBridge.RegisterRunContextProvider(ModId, () => _spireScanner?.Context);
                SpireAdvisor.SpireObsBridge.EnsureObsHooksInstalled(SharedModContract.SharedObsHarmonyId);
                _spireHooksInstalled = true;
            }

            _spireFrameSource = new FrameSource(spireVocabJson, catalogHash, engLocJson, initialResetFlags);
            // The networks know solo runs only: in a multiplayer run they play the own seat as if it were alone.
            _spireFrameSource.SoloSeat = true;
            _spireScanner = new Scanner(_spireFrameSource);
            GD.Print($"[Sts2SpireSpirit] SpireNet pure-.NET engine ready (vocab=0x{unchecked((uint)_spireFrameSource.Vocab.Hash):X8}, rf={_spireFrameSource.EffectiveResetFlags}, drawHooks={DrawKnowledgeTracker.IsFullyInstalled})");
            DebugLog.Print("Debug logging is enabled");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[Sts2SpireSpirit] SpireNet init failed: {ex.Message}");
            _spireFrameSource = null;
            _spireScanner = null;
        }
    }

    private static readonly string?[] KnownModelProbeKeys =
        { "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL", null };

    private static bool TryResolveAnySnm(ModStorage storage, out string relPath, out bool fromUserData)
    {
        foreach (string? key in KnownModelProbeKeys)
        {
            (string? userPath, _) = CharacterModelResolver.ResolveSnm(name => storage.Exists(name), key);
            if (!string.IsNullOrEmpty(userPath))
            {
                relPath = userPath;
                fromUserData = true;
                return true;
            }
            (string? modPath, _) = CharacterModelResolver.ResolveSnm(name => storage.ModFolderFileExists(name), key);
            if (!string.IsNullOrEmpty(modPath))
            {
                relPath = modPath;
                fromUserData = false;
                return true;
            }
        }
        (string? userCoop, _) = CharacterModelResolver.ResolveCoopSnm(name => storage.Exists(name), null);
        if (!string.IsNullOrEmpty(userCoop))
        {
            relPath = userCoop;
            fromUserData = true;
            return true;
        }
        (string? modCoop, _) = CharacterModelResolver.ResolveCoopSnm(name => storage.ModFolderFileExists(name), null);
        if (!string.IsNullOrEmpty(modCoop))
        {
            relPath = modCoop;
            fromUserData = false;
            return true;
        }
        relPath = string.Empty;
        fromUserData = false;
        return false;
    }

    private static bool TryPeekAnyBundledSnmHeader(ModStorage storage, out int catalogHash, out int resetFlags)
    {
        catalogHash = 0;
        resetFlags = FrameSource.ResetFlags;
        if (!TryResolveAnySnm(storage, out string relPath, out bool fromUserData))
        {
            return false;
        }
        byte[]? bytes = fromUserData ? storage.ReadBytes(relPath) : storage.ReadModFolderBytes(relPath);
        if (bytes == null || !SharedSnmModelCache.TryPeekHeader(bytes, out SnmHeaderInfo header))
        {
            return false;
        }
        catalogHash = header.CatalogHash;
        if (header.ResetFlags != 0)
        {
            resetFlags = header.ResetFlags;
        }
        return true;
    }

    private static bool HasAnySpireNetModel(ModStorage storage)
    {
        if (TryResolveAnySnm(storage, out _, out _))
        {
            return true;
        }
        foreach (string entry in storage.ListModFolder())
        {
            if (entry.EndsWith(".snm", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        if (storage.FolderExists("models"))
        {
            foreach (string entry in storage.List("models"))
            {
                if (entry.EndsWith(".snm", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Activates the model for a character. Unless <paramref name="wait"/> is set, weights are parsed on a
    /// worker thread and this returns false until they are ready, so switching never stalls a frame.
    /// </summary>
    private static bool TrySwitchSpireNetModel(string? characterKey, bool wait = false)
    {
        _snmLoadError = string.Empty;
        if (_storage == null)
        {
            return false;
        }

        ModStorage storage = _storage;
        (string? relPath, string displayName) = CharacterModelResolver.ResolveSnm(name => storage.Exists(name), characterKey);
        bool fromUserData = relPath != null;
        if (relPath == null)
        {
            (relPath, displayName) = CharacterModelResolver.ResolveSnm(name => storage.ModFolderFileExists(name), characterKey);
        }

        _noModelForCharacter = string.IsNullOrEmpty(relPath);
        if (string.IsNullOrEmpty(relPath))
        {
            return false;
        }

        string cacheKey = SharedSnmModelCache.MakeKey(ModId, fromUserData, relPath);
        if (_activeSnm != null && string.Equals(_activeSnmKey, cacheKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
        SnmLoadState state = SharedSnmModelCache.TryGetOrStartLoad(
            cacheKey,
            () => fromUserData ? storage.ReadBytes(relPath) : storage.ReadModFolderBytes(relPath),
            out SpireNetModel? cached,
            out string loadErr,
            wait: wait,
            nowMs: nowMs);
        if (state == SnmLoadState.Pending)
        {
            return false;
        }
        if (state != SnmLoadState.Ready || cached == null)
        {
            _snmLoadError = $"Failed loading SpireNet {displayName}: {loadErr}";
            GD.PrintErr($"[Sts2SpireSpirit] {_snmLoadError}");
            return false;
        }

        _activeSnm = cached;
        _activeSnmKey = cacheKey;
        _activeSnmTag = $"Dread:{displayName}";
        _spireFrameSource?.SetResetFlags(cached.ResetFlags);
        GD.Print($"[Sts2SpireSpirit] Active SpireNet model -> {displayName} (char={characterKey ?? "default"}, d={cached.DModel}, layers={cached.NLayers}, rf={cached.ResetFlags})");
        return true;
    }

    private static void ResetSpireNetRunState()
    {
        _spireStepId = 0;
        _unsupportedRouteKey = string.Empty;
        _lastSpireDispatchedHash = 0;
        _lastSpireDispatchedAction = -1;
        _lastSpireDispatchedAtMs = 0;
        ForgetViewedCardReward();
        SkippedCardRewards.Clear();
        _skippedPacksCheckedAt = 0;
        _shopState = _shopLeftWithoutRemoval = 0;
        SpireCycleGuard.Reset();
        _maskModel = null;
        ShopPotionTracker.Reset();
        Neutral.Reset();
        Assist.CurrentSelection = null;
        _overlay?.ResetEvaluation();
    }

    private static void ForgetViewedCardReward()
    {
        _lastViewedCardReward = null;
        _lastViewedCardRewardCards = null;
    }

    /// <summary>
    /// Whether the network would skip a pack it has seen if it opened it once more now; null when that cannot be told yet. Encodes the
    /// screen that would open and shows nothing. The cards stay as they were seen, because the game applies new relics only to a pack
    /// that was never opened; the choices next to them (sacrifice, reroll) are those of now.
    /// </summary>
    private static async Task<bool?> WouldSkipCardRewardAsync(
        CardReward reward,
        List<CardCreationResult> cards,
        Decision rewardDecision,
        int localSeat,
        TrainingMasks? masks)
    {
        if (_spireFrameSource == null || _activeSnm is not { } model || _spireScanner == null || rewardDecision.Episode == null)
        {
            return null;
        }
        try
        {
            Decision pack = SpireAdvisor.SpireObsBridge.BuildCardRewardPreInferDecision(
                reward, cards, CardRewardAlternative.Generate(reward), rewardDecision.Episode, localSeat);
            if (pack.Episode.Run.Players is { Count: > 1 } players)
            {
                SoloSeatView.RemoveMultiplayerMoves(pack, players[localSeat]);
            }
            SpireNetFrame frame = SpireNetFrame.Parse(_spireFrameSource.Encode(pack, _spireScanner.Episode, _spireStepId, 0));
            int[] bans = masks?.CardPackBans(frame) ?? Array.Empty<int>();
            SpireNetPrediction pred = await Task.Run(() => model.Predict(frame, bans));
            if (pred.BestAction < 0 || pred.BestAction >= pack.Actions.Count)
            {
                return null;
            }
            return pack.Actions[pred.BestAction].Source is { Kind: RefKind.CardRewardAlt } choice
                && string.Equals(choice.CardRewardAlt.OptionId, "Skip", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            LogOnce("Looking back at a card pack failed", ex);
            return null;
        }
    }

    /// <summary>
    /// Follows card packs that are closed without taking a card, whoever makes the moves, so that <see cref="LoopBans"/> can keep them
    /// from being proposed again and again (<see cref="SkippedPack"/>).
    /// </summary>
    private static async Task TrackSkippedCardRewardsAsync(Decision decision, int localSeat, ulong state, TrainingMasks? masks)
    {
        if (decision.Kind == DecisionKind.CardReward && decision.Context is CardRewardContext crc)
        {
            _lastViewedCardReward = crc.Reward;
            _lastViewedCardRewardCards = crc.Options.ToList();
            return;
        }
        if (decision.Kind == DecisionKind.Reward && decision.Context is RewardContext rc)
        {
            List<Reward> offered = rc.Set.Rewards;
            bool closed = _lastViewedCardReward is { SuccessfullySelected: false } last && offered.Contains(last);
            if (closed)
            {
                SkippedCardRewards[_lastViewedCardReward!] = new SkippedCardReward(new SkippedPack(), _lastViewedCardRewardCards!);
            }
            ForgetViewedCardReward();
            if (!closed && state == _skippedPacksCheckedAt)
            {
                return;
            }
            _skippedPacksCheckedAt = state;
            foreach ((CardReward reward, SkippedCardReward seen) in SkippedCardRewards.ToList())
            {
                if (reward.SuccessfullySelected)
                {
                    SkippedCardRewards.Remove(reward);
                }
                else if (offered.Contains(reward))
                {
                    if (await WouldSkipCardRewardAsync(reward, seen.Cards, decision, localSeat, masks) is { } skips)
                    {
                        seen.Pack.Answer(skips);
                    }
                    else
                    {
                        _skippedPacksCheckedAt = 0; // stays closed; asked again on the next tick
                    }
                }
            }
            return;
        }
        if (decision.Kind != DecisionKind.Map)
        {
            ForgetViewedCardReward();
        }
        if (decision.Kind == DecisionKind.Combat)
        {
            SkippedCardRewards.Clear();
        }
    }

    /// <summary>Remembers the shop in which the network opened the removal of a card only to leave it again.</summary>
    private static void TrackShopRemoval(Decision decision, int wanted, ulong state)
    {
        if (decision.Kind == DecisionKind.Shop)
        {
            _shopState = state;
        }
        else if (decision.Context is CardSelectContext { Kind: CardSelectKind.DeckRemoval }
            && wanted >= 0 && wanted < decision.Actions.Count && decision.Actions[wanted].Verb == Verb.Cancel)
        {
            _shopLeftWithoutRemoval = _shopState;
        }
    }

    /// <summary>
    /// Moves that only lead back to the same screen, also when the player makes them: a card pack that would be skipped again, a removal
    /// the network would leave again, and the option of the Trial event that merely asks whether to give up the run.
    /// </summary>
    private static List<int> LoopBans(Decision decision, int localSeat, ulong state)
    {
        var bans = new List<int>();
        var eventOptions = new List<EventOptionActionInfo>();
        for (int i = 0; i < decision.Actions.Count; i++)
        {
            LegalAction a = decision.Actions[i];
            if (a.Seat != localSeat || a.Verb != Verb.ChooseOption)
            {
                continue;
            }
            switch (a.Source.Kind)
            {
                case RefKind.Reward when a.Source.Reward is CardReward pack
                    && SkippedCardRewards.TryGetValue(pack, out SkippedCardReward? seen) && seen.Pack.LeaveAlone:
                case RefKind.ShopEntry when a.Source.ShopEntry is MerchantCardRemovalEntry && state == _shopLeftWithoutRemoval:
                    bans.Add(i);
                    break;
                case RefKind.EventOption:
                    eventOptions.Add(new EventOptionActionInfo(i, a.Source.EventOption.TextKey));
                    break;
            }
        }
        bans.AddRange(UxGuardRules.GetUnsafeEventOptionBans(eventOptions));
        return bans;
    }

    private static PotionDiscardScene ToPotionDiscardScene(DecisionKind kind) => kind switch
    {
        DecisionKind.Combat => PotionDiscardScene.Combat,
        DecisionKind.Map => PotionDiscardScene.Map,
        DecisionKind.Rest => PotionDiscardScene.Rest,
        DecisionKind.Reward => PotionDiscardScene.Reward,
        DecisionKind.Shop => PotionDiscardScene.Shop,
        DecisionKind.Event => PotionDiscardScene.Event,
        _ => PotionDiscardScene.Other,
    };

    private static Dictionary<int, string> SnapshotOwnedPotions(Player player)
    {
        var owned = new Dictionary<int, string>();
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i] is { } p && !p.HasBeenRemovedFromState)
            {
                owned[i] = p.Id.Entry;
            }
        }
        return owned;
    }

    private static bool HasUnclaimedProcurablePotionReward(Decision decision, RunState run, Player localPlayer)
    {
        if (decision.Context is not RewardContext rc || rc.Set == null)
        {
            return false;
        }
        List<Reward> rewards = rc.Set.Rewards;
        for (int i = 0; i < rewards.Count; i++)
        {
            Reward r = rewards[i];
            if (r.SuccessfullySelected || r is LinkedRewardSet || r.ParentRewardSet != null)
            {
                continue;
            }
            if (r is PotionReward { Potion: { } potion }
                && Hook.ShouldProcurePotion(run, localPlayer.Creature.CombatState, potion, localPlayer))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ShopHasAffordableProcurablePotion(Decision decision, RunState run, Player localPlayer)
    {
        if (decision.Context is not ShopContext sc || sc.Inventory == null)
        {
            return false;
        }
        List<MerchantEntry> entries = sc.Inventory.AllEntries;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i] is MerchantPotionEntry { IsStocked: true, EnoughGold: true, Model: { } potion }
                && Hook.ShouldProcurePotion(run, localPlayer.Creature.CombatState, potion, localPlayer))
            {
                return true;
            }
        }
        return false;
    }

    private static bool EventHasPotionOption(Decision decision, int localSeat)
    {
        if (decision.Context is not EventContext ec || ec.Finished)
        {
            return false;
        }
        var clickableOptionIndices = new HashSet<int>();
        for (int i = 0; i < decision.Actions.Count; i++)
        {
            LegalAction a = decision.Actions[i];
            if (a.Seat == localSeat && a.Verb == Verb.ChooseOption && a.Source.Kind == RefKind.EventOption)
            {
                clickableOptionIndices.Add(a.Source.Index);
            }
        }
        for (int k = 0; k < ec.Options.Count; k++)
        {
            EventOptionInfo opt = ec.Options[k];
            if (opt.Synthesized || opt.Index < 0 || opt.IsLocked || opt.IsProceed)
            {
                continue;
            }
            if (clickableOptionIndices.Count > 0 && !clickableOptionIndices.Contains(opt.Index))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(opt.TextKey) && PotionDiscardGuard.EventPotionOptionKeys.Contains(opt.TextKey))
            {
                return true;
            }
            if (opt.Relic != null && PotionDiscardGuard.PotionGrantingRelics.Contains(opt.Relic.Id.Entry))
            {
                return true;
            }
            for (int m = 0; m < opt.Models.Count; m++)
            {
                if (opt.Models[m] is RelicModel rm && PotionDiscardGuard.PotionGrantingRelics.Contains(rm.Id.Entry))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static List<int> BuildSpireNetExtraBans(Decision decision, RunState run, Player localPlayer, int localSeat, ulong state)
    {
        int n = decision.Actions.Count;
        if (n <= 1)
        {
            return new List<int>();
        }

        // 1. What only leads back to the same screen.
        List<int> bans = LoopBans(decision, localSeat, state);
        if (!GuardOptions.Enabled)
        {
            return bans;
        }

        var ownedRelics = new List<string>(localPlayer.Relics.Count);
        for (int r = 0; r < localPlayer.Relics.Count; r++)
        {
            ownedRelics.Add(localPlayer.Relics[r].Id.Entry);
        }

        // 2. On Reward screen: claim BOWLER_HAT / DRAGON_FRUIT before Gold (unless ECTOPLASM),
        //    and claim Gold / Relic before opening CardReward / SpecialCardReward.
        if (decision.Kind == DecisionKind.Reward)
        {
            var rewardInfos = new List<RewardActionInfo>(n);
            for (int i = 0; i < n; i++)
            {
                LegalAction a = decision.Actions[i];
                if (a.Seat != localSeat || a.Verb != Verb.ChooseOption || a.Source.Kind != RefKind.Reward)
                {
                    continue;
                }
                RewardActionKind rk = a.Source.Reward switch
                {
                    GoldReward => RewardActionKind.Gold,
                    RelicReward => RewardActionKind.Relic,
                    CardReward => RewardActionKind.Card,
                    SpecialCardReward => RewardActionKind.SpecialCard,
                    _ => RewardActionKind.Other,
                };
                string relicId = a.Source.Reward is RelicReward { Relic: { } rel } ? rel.Id.Entry : string.Empty;
                rewardInfos.Add(new RewardActionInfo(i, rk, relicId));
            }
            List<int> rewardBans = UxGuardRules.GetRewardOrderingBans(rewardInfos, ownedRelics, GuardOptions.PrioritizeFreeRewards);
            for (int i = 0; i < rewardBans.Count; i++)
            {
                if (!bans.Contains(rewardBans[i]))
                {
                    bans.Add(rewardBans[i]);
                }
            }
        }

        // 3. Block pointless DiscardPotion (aligned with SpireAdvisor v1.9.0 ux_guard.py / cycle.py).
        if (GuardOptions.BlockPointlessPotionDiscard)
        {
            var discardActions = new List<PotionSlotAction>();
            var useActions = new List<PotionSlotAction>();
            IReadOnlyList<PotionModel?> slots = localPlayer.PotionSlots;
            for (int i = 0; i < n; i++)
            {
                LegalAction a = decision.Actions[i];
                if (a.Seat != localSeat || a.Source.Kind != RefKind.PotionSlot)
                {
                    continue;
                }
                int slotIdx = a.Source.Index;
                string pid = slotIdx >= 0 && slotIdx < slots.Count && slots[slotIdx] != null
                    ? slots[slotIdx]!.Id.Entry
                    : string.Empty;
                if (a.Verb == Verb.DiscardPotion)
                {
                    discardActions.Add(new PotionSlotAction(i, slotIdx, pid));
                }
                else if (a.Verb == Verb.UsePotion)
                {
                    useActions.Add(new PotionSlotAction(i, slotIdx, pid));
                }
            }

            if (discardActions.Count > 0)
            {
                PotionDiscardScene scene = ToPotionDiscardScene(decision.Kind);
                EventContext? evCtx = decision.Kind == DecisionKind.Event ? decision.Context as EventContext : null;
                var ctx = new PotionDiscardContext
                {
                    Scene = scene,
                    BeltFull = localPlayer.MaxPotionCount > 0 && !localPlayer.HasOpenPotionSlots,
                    OwnedRelicIds = ownedRelics,
                    HasUnclaimedProcurablePotionReward = decision.Kind == DecisionKind.Reward
                        && HasUnclaimedProcurablePotionReward(decision, run, localPlayer),
                    ShopHasAffordableProcurablePotion = decision.Kind == DecisionKind.Shop
                        && ShopHasAffordableProcurablePotion(decision, run, localPlayer),
                    ShopBoughtSlots = decision.Kind == DecisionKind.Shop ? ShopPotionTracker.BoughtSlots : null,
                    EventId = evCtx?.EventId,
                    EventIsFinished = evCtx?.Finished ?? false,
                    EventHasPotionOption = decision.Kind == DecisionKind.Event && EventHasPotionOption(decision, localSeat),
                    DiscardActions = discardActions,
                    UseActions = useActions,
                };

                List<int> discardBans = PotionDiscardGuard.GetBannedActionIndices(ctx);
                for (int i = 0; i < discardBans.Count; i++)
                {
                    if (!bans.Contains(discardBans[i]))
                    {
                        bans.Add(discardBans[i]);
                    }
                }
            }
        }

        // 4. CardSelect guardrails: prevent Cancel loop on DeckUpgrade/DeckEnchant and avoid duplicating Curses on Dolly's Mirror.
        if (decision.Kind == DecisionKind.CardSelect && decision.Context is CardSelectContext csc)
        {
            if (csc.Kind is CardSelectKind.DeckUpgrade or CardSelectKind.DeckEnchant)
            {
                for (int i = 0; i < n; i++)
                {
                    if (decision.Actions[i].Verb == Verb.Cancel && !bans.Contains(i))
                    {
                        bans.Add(i);
                    }
                }
            }

            string promptFullKey = string.IsNullOrEmpty(csc.PromptKey)
                ? string.Empty
                : $"{csc.PromptTable}/{csc.PromptKey}";
            if (string.Equals(promptFullKey, UxGuardRules.DollysMirrorPromptKey, StringComparison.Ordinal))
            {
                var candidates = new List<CardSelectCandidateInfo>(n);
                for (int i = 0; i < n; i++)
                {
                    LegalAction a = decision.Actions[i];
                    if (a.Seat == localSeat && a.Verb == Verb.SelectCard && a.Source.Object is CardModel cm)
                    {
                        candidates.Add(new CardSelectCandidateInfo(i, cm.Type == CardType.Curse));
                    }
                }
                List<int> curseBans = UxGuardRules.GetDollysMirrorCurseBans(promptFullKey, candidates);
                for (int i = 0; i < curseBans.Count; i++)
                {
                    if (!bans.Contains(curseBans[i]))
                    {
                        bans.Add(curseBans[i]);
                    }
                }
            }

            if (string.Equals(promptFullKey, UxGuardRules.GamblingChipPromptKey, StringComparison.Ordinal))
            {
                bool hasConfirm = false;
                var chipCandidates = new List<FiddleChipCandidateInfo>(n);
                for (int i = 0; i < n; i++)
                {
                    LegalAction a = decision.Actions[i];
                    if (a.Seat != localSeat)
                    {
                        continue;
                    }
                    if (a.Verb == Verb.ConfirmSelection)
                    {
                        hasConfirm = true;
                    }
                    else if (a.Verb == Verb.SelectCard && a.Source.Object is CardModel cm)
                    {
                        bool hasSly = SpireAdvisor.SpireObsBridge.CardHasSly(cm);
                        chipCandidates.Add(new FiddleChipCandidateInfo(i, cm.Id.Entry, hasSly));
                    }
                }
                List<int> chipBans = UxGuardRules.GetFiddleGamblingChipBans(promptFullKey, ownedRelics, hasConfirm, chipCandidates);
                for (int i = 0; i < chipBans.Count; i++)
                {
                    if (!bans.Contains(chipBans[i]))
                    {
                        bans.Add(chipBans[i]);
                    }
                }
            }
        }

        return bans;
    }

    /// <summary>
    /// The masks a network was trained and measured with. The screen is polled, so a state is observed once, until a move was sent and
    /// the screen changed; a state that a third move did not change is observed again, which bans that move on a menu.
    /// </summary>
    private static int[] ObserveTrainingMasks(SpireNetModel model, TrainingMaskIds ids, SpireNetFrame frame, ulong hash, int episode)
    {
        if (!ReferenceEquals(_maskModel, model))
        {
            _maskModel = model;
            _masks = new TrainingMasks(ids);
            _maskHash = 0;
            _maskDispatches = 0;
        }
        if (hash != _maskHash || _maskDispatches >= 3)
        {
            _maskBans = _masks!.Observe(frame, model, episode);
            _maskHash = hash;
            _maskDispatches = 0;
        }
        return _maskBans;
    }

    private static SpireNetPrediction TryApplySafePoisonLethalOverride(
        Decision decision,
        SpireNetFrame parsedFrame,
        RunState run,
        int localSeat,
        SpireNetPrediction pred)
    {
        if (!GuardOptions.Enabled
            || decision.Kind != DecisionKind.Combat
            || decision.Context is not CombatContext cc
            || pred.BestAction < 0
            || pred.BestAction >= decision.Actions.Count)
        {
            return pred;
        }

        LegalAction chosen = decision.Actions[pred.BestAction];
        if (chosen.Seat != localSeat || chosen.Verb is not (Verb.PlayCard or Verb.DiscardPotion))
        {
            return pred;
        }

        int endTurnIdx = -1;
        for (int i = 0; i < decision.Actions.Count; i++)
        {
            LegalAction a = decision.Actions[i];
            if (a.Seat == localSeat && a.Verb == Verb.EndTurn)
            {
                endTurnIdx = i;
                break;
            }
        }
        if (endTurnIdx < 0 || endTurnIdx == pred.BestAction)
        {
            return pred;
        }

        int nCre = parsedFrame.RowCounts[SpireNetSchema.TCreatures];
        var enemies = new List<EnemyPoisonSnapshot>(nCre);
        for (int r = 0; r < nCre; r++)
        {
            int kind = parsedFrame.GetCell(SpireNetSchema.TCreatures, r, CreatureC.Kind);
            if (kind == SpireNetSchema.CreatureKindEnemy)
            {
                bool alive = parsedFrame.GetCell(SpireNetSchema.TCreatures, r, CreatureC.Alive) != 0;
                int hp = parsedFrame.GetCell(SpireNetSchema.TCreatures, r, CreatureC.Hp);
                int poisonNext = parsedFrame.GetCell(SpireNetSchema.TCreatures, r, CreatureC.PoisonNextTurn);
                enemies.Add(new EnemyPoisonSnapshot(alive, hp, poisonNext));
            }
        }

        var enemyPowers = new List<string>();
        var playerPowers = new List<string>();
        for (int i = 0; i < cc.Creatures.Count; i++)
        {
            Creature c = cc.Creatures[i];
            if (i >= cc.AllyCount)
            {
                for (int p = 0; p < c.Powers.Count; p++)
                {
                    enemyPowers.Add(c.Powers[p].Id.Entry);
                }
            }
            else if (c.IsPlayer && c.IsAlive)
            {
                for (int p = 0; p < c.Powers.Count; p++)
                {
                    playerPowers.Add(c.Powers[p].Id.Entry);
                }
            }
        }

        var playerRelics = new List<string>();
        var handCards = new List<string>();
        var drawCards = new List<string>();
        for (int s = 0; s < run.Players.Count; s++)
        {
            Player p = run.Players[s];
            for (int r = 0; r < p.Relics.Count; r++)
            {
                playerRelics.Add(p.Relics[r].Id.Entry);
            }
            if (p.Creature.IsAlive && p.PlayerCombatState is { } pcs)
            {
                IReadOnlyList<CardModel> hand = pcs.Hand.Cards;
                for (int h = 0; h < hand.Count; h++)
                {
                    handCards.Add(hand[h].Id.Entry);
                }
                IReadOnlyList<CardModel> draw = pcs.DrawPile.Cards;
                for (int dr = 0; dr < draw.Count; dr++)
                {
                    drawCards.Add(draw[dr].Id.Entry);
                }
            }
        }

        var ctx = new PoisonLethalContext
        {
            EndTurnActionIndex = endTurnIdx,
            Enemies = enemies,
            AllEnemyPowerIds = enemyPowers,
            AlivePlayerPowerIds = playerPowers,
            PlayerRelicIds = playerRelics,
            HandCardIds = handCards,
            DrawCardIds = drawCards,
        };
        return UxGuardRules.IsSafePoisonLethal(ctx)
            ? UxGuardRules.ApplyPoisonLethalOverride(pred, endTurnIdx)
            : pred;
    }

    /// <summary>
    /// Handles the current tick using the native pure-.NET SpireNet (.snm) engine
    /// (supports both singleplayer specialists and multiplayer co-op by controlling only the local seat).
    /// </summary>
    private static string DescribeUnknownCards(IReadOnlyCollection<string> entries)
    {
        const int maxNames = 3;
        if (entries.Count == 0)
        {
            return string.Empty;
        }
        string names = string.Join(", ", entries.Take(maxNames).Select(entry =>
        {
            if (!UnknownCardModels.TryGetValue(entry, out CardModel? card))
            {
                card = ModelDb.AllCards.FirstOrDefault(c => c.Id.Entry == entry);
                UnknownCardModels[entry] = card;
            }
            return card?.Title ?? entry;
        }));
        return entries.Count > maxNames ? $"{names} (+{entries.Count - maxNames})" : names;
    }

    // Outside combat the figures come from the neutral evaluation; the recommendations stay the screen's own.
    private static SpireNetPrediction WithNeutralFigures(SpireNetPrediction screen, NeutralEvaluation.View? neutral)
    {
        if (neutral is not { ForecastOnly: false } view)
        {
            return screen;
        }
        return new SpireNetPrediction
        {
            Logits = screen.Logits,
            Probabilities = screen.Probabilities,
            BestAction = screen.BestAction,
            Value = view.Current?.Value ?? float.NaN,
            WinProbability = view.Current?.WinProbability ?? float.NaN,
            PredictedRemainingFloors = view.Current?.PredictedRemainingFloors ?? float.NaN,
            PredictedPostHpRatio = float.NaN,
        };
    }

    private static readonly Stopwatch ChoiceClock = new(); // since the options on the screen could first be taken
    private static int _choiceKey;

    // Outside of fights full auto has its own pace, or the choices flash by.
    private static float LookSeconds(float delaySec) => _overlay is { LookSeconds: > 0 and var s } ? s : delaySec;

    private static bool LookedLongEnough(Decision decision, bool inCombat, bool single, Stopwatch actionTimer, float delaySec)
    {
        var key = new HashCode();
        key.Add(decision.Kind);
        foreach (var action in decision.Actions)
        {
            key.Add(action.Verb);
        }
        int now = key.ToHashCode();
        if (!ChoiceClock.IsRunning || now != _choiceKey)
        {
            _choiceKey = now;
            ChoiceClock.Restart();
        }
        double waited = actionTimer.Elapsed.TotalSeconds;
        if (inCombat)
        {
            return waited >= delaySec;
        }
        // Taking rewards and screens with nothing to choose need less time; an event's text is there to be read.
        bool brief = _overlay is { LookSeconds: > 0 } && (decision.Kind == DecisionKind.Reward || (single && decision.Kind != DecisionKind.Event));
        return Math.Min(waited, ChoiceClock.Elapsed.TotalSeconds) >= LookSeconds(delaySec) * (brief ? 0.5 : 1);
    }

    private static async Task<bool> TryStepSpireNetAsync(
        Stopwatch actionTimer,
        Stopwatch clock,
        float delaySec,
        HudStrings strings,
        Action<long> setNotReadySince,
        Func<long> getNotReadySince)
    {
        if (_spireScanner == null || _spireFrameSource == null)
        {
            return false;
        }

        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        if (run == null || run.Players.Count == 0)
        {
            return false;
        }

        Player? localPlayer = ResolveLocalPlayer(run);
        if (localPlayer == null)
        {
            return false;
        }

        bool isMultiplayer = run.Players.Count > 1;
        string charKey = localPlayer.Character.Id.Entry;
        string routeKey = isMultiplayer ? $"COOP:{charKey}" : charKey;
        if (!string.Equals(_activeCharacterKey, routeKey, StringComparison.OrdinalIgnoreCase) || _activeSnm == null)
        {
            if (routeKey == _unsupportedRouteKey || !TrySwitchSpireNetModel(charKey))
            {
                if (!string.IsNullOrEmpty(_snmLoadError))
                {
                    _stepOnceRequested = false;
                    _pendingManualActionId = -1;
                    _overlay?.UpdateHeader(_mode, delaySec, _snmLoadError);
                    _overlay?.ClearRecommendations(_snmLoadError);
                    return true;
                }
                if (routeKey != _unsupportedRouteKey && !_noModelForCharacter)
                {
                    return false;
                }
                _unsupportedRouteKey = routeKey;
                _stepOnceRequested = false;
                _pendingManualActionId = -1;
                _overlay?.UpdateHeader(_mode, delaySec, strings.StatusUnsupportedCharacter);
                _overlay?.ClearRecommendations(strings.StatusUnsupportedCharacter);
                return true;
            }
            _activeCharacterKey = routeKey;
        }

        if (_activeSnm == null)
        {
            return false;
        }

        if (Assist.Running)
        {
            return true;
        }

        ScanResult scan;
        try
        {
            long scanStart = Stopwatch.GetTimestamp();
            scan = _spireScanner.Scan();
            TickTimings.Record(TickStage.Scan, scanStart);
        }
        catch (Exception ex)
        {
            _overlay?.UpdateHeader(_mode, delaySec, string.Empty);
            _overlay?.SetDecisionTransition($"Scan wait: {ex.Message}");
            LogOnce("Scan failed", ex);
            return true;
        }

        if (scan.State == ScanState.NoRun)
        {
            return true;
        }

        if (scan.State == ScanState.Busy)
        {
            long now = clock.ElapsedMilliseconds;
            bool auto = _mode == AiModMode.AutoFullRun
                || (_mode == AiModMode.AutoCombat && CombatManager.Instance?.IsInProgress == true);
            bool step = _stepOnceRequested && _pendingManualActionId < 0;
            ChoiceClock.Reset(); // the time to look starts when the screen is ready
            if ((step || (auto && actionTimer.Elapsed.TotalSeconds >= (CombatManager.Instance?.IsInProgress == true ? delaySec : LookSeconds(delaySec) / 2)))
                && !SaveLoadTracker.IsInSettleGrace(now)
                && TryAdvanceNonDecisionUi(now, atOnce: step))
            {
                _stepOnceRequested = false;
                actionTimer.Restart();
                return true;
            }
            if (getNotReadySince() < 0) setNotReadySince(now);
            _overlay?.UpdateHeader(_mode, delaySec, string.Empty);
            long waited = now - getNotReadySince();
            // Keeps the last evaluation readable; only the recommendations are greyed out.
            _overlay?.SetDecisionTransition(waited >= 2000 ? strings.StatusWaiting : strings.StatusTransition);
            if (auto && waited >= StuckMs && scan.Note != _lastWaitNote)
            {
                // So that the game's log tells which screen has stopped the automatic play.
                _lastWaitNote = scan.Note;
                GD.Print($"[Sts2SpireSpirit] No move for {waited / 1000} s: {scan.Note}, on top {ActiveScreenContext.Instance.GetCurrentScreen()?.GetType().Name}");
            }
            return true;
        }

        _lastWaitNote = string.Empty;
        setNotReadySince(-1);
        Assist.CurrentSelection = scan.Selection;

        // Runs for single-action screens too: after a choice often only "Proceed" is left.
        NeutralEvaluation.View? neutral = Neutral.Tick(_spireFrameSource, _activeSnm, scan.Decision, run, localPlayer,
            scan.LocalSeat, _spireScanner.Episode, _spireStepId);

        bool isInCombatDecision = scan.Decision.Kind == DecisionKind.Combat
            || (scan.Decision.Kind == DecisionKind.CardSelect && CombatManager.Instance?.IsInProgress == true);
        bool shouldAutoAct = !scan.Preview &&
            (_mode == AiModMode.AutoFullRun ||
            (_mode == AiModMode.AutoCombat && isInCombatDecision));

        bool isSharedCoopVote = IsCoopSharedVoteDecision(scan.Decision, isMultiplayer);

        // Auto-advance unambiguous host-auto steps (e.g., single choice, confirm selection, or free gold reward).
        // When not auto-acting (e.g., Advisor mode), still refresh the HUD with the single 100% action so the
        // overlay never freezes on stale buttons from the previous screen.
        if (scan.State == ScanState.Auto && scan.AutoIndex >= 0 && scan.AutoIndex < scan.Decision.Actions.Count)
        {
            int nAuto = scan.Decision.Actions.Count;
            float[] autoProbs = new float[nAuto];
            autoProbs[scan.AutoIndex] = 1.0f;
            var autoPred = new SpireNetPrediction
            {
                Logits = autoProbs,
                Probabilities = autoProbs,
                BestAction = scan.AutoIndex,
                Value = float.NaN,
                WinProbability = float.NaN,
                PredictedRemainingFloors = float.NaN,
                PredictedPostHpRatio = float.NaN,
            };
            if (_pendingManualActionId >= 0 && _pendingManualState != 0)
            {
                // The click was made on the screen before.
                _pendingManualActionId = -1;
                _stepOnceRequested = false;
            }
            _displayedState = 0; // a screen with one possible move is not encoded
            (string autoBanner, bool autoBannerIsError) = WithModeWarning(run, strings, _pauseBanner, isError: true);
            _overlay?.UpdateHeader(_mode, delaySec, string.Empty);
            _overlay?.UpdateSpireNetRecommendations(
                scan.Decision,
                WithNeutralFigures(autoPred, neutral),
                run.TotalFloor,
                localPlayer.Creature.MaxHp,
                scan.PlayerCount,
                0.0,
                _activeSnmTag,
                autoBanner,
                showFloatingBadges: true,
                alertIsError: autoBannerIsError,
                localSeat: scan.LocalSeat,
                stateKey: neutral?.State ?? 0,
                forecast: neutral?.Forecast,
                preview: scan.Preview);

            long autoNowMs = clock.ElapsedMilliseconds;
            bool autoLooked = LookedLongEnough(scan.Decision, isInCombatDecision, single: true, actionTimer, delaySec);
            bool waitAfterAutoVote = ActionQueueActivityClassifier.ShouldWaitAfterLocalCoopVote(
                isMultiplayer,
                IsCoopVoteAction(scan.Decision, scan.AutoIndex),
                HasLocalSeatVoted(scan.Decision, scan.LocalSeat),
                manualStepRequested: _stepOnceRequested);
            bool allowAutoStep = shouldAutoAct
                && !waitAfterAutoVote
                && !SaveLoadTracker.IsInSettleGrace(autoNowMs)
                && autoLooked;
            if (!scan.Preview && (allowAutoStep || _stepOnceRequested))
            {
                SaveLoadSnapshot autoGen = CaptureSaveLoadSnapshot();
                _stepOnceRequested = false;
                _pendingManualActionId = -1;
                actionTimer.Restart();
                await ExecuteSpireNetActionAsync(scan.Decision, scan.AutoIndex, scan.LocalSeat, autoGen);
            }
            return true;
        }

        if (scan.State != ScanState.Ask || scan.Decision.Actions.Count == 0)
        {
            return true;
        }

        // Previews show a state mid-resolution, so nothing that remembers past states sees them.
        if (!scan.Preview)
        {
            ShopPotionTracker.Sync(
                ToPotionDiscardScene(scan.Decision.Kind),
                run.TotalFloor,
                localPlayer.Gold,
                SnapshotOwnedPotions(localPlayer));
        }

        byte[] frameBytes;
        long encodeStart = Stopwatch.GetTimestamp();
        try
        {
            frameBytes = _spireFrameSource.Encode(scan.Decision, _spireScanner.Episode, ++_spireStepId, 0);
        }
        catch (Exception ex)
        {
            _overlay?.UpdateHeader(_mode, delaySec, string.Empty);
            if (!scan.Preview)
            {
                _overlay?.SetDecisionTransition($"Encode wait: {ex.Message}");
            }
            LogOnce("Encoding failed", ex);
            return true;
        }

        ulong frameHash = FrameSource.ContentHash(frameBytes);
        SpireNetFrame parsedFrame = SpireNetFrame.Parse(frameBytes);
        TickTimings.Record(TickStage.Encode, encodeStart);
        string unknownCards = DescribeUnknownCards(_spireFrameSource.Vocab.UnknownCards);
        SpireNetRoomKey roomKey = SpireNetCycleGuard.ExtractRoomKey(parsedFrame, _spireScanner.Episode);
        SpireNetModel activeSnm = _activeSnm;
        SaveLoadSnapshot genBefore = CaptureSaveLoadSnapshot();
        TrainingMaskIds? trained = activeSnm.MaskIds;
        int[] trainedBans = trained != null && !scan.Preview
            ? ObserveTrainingMasks(activeSnm, trained, parsedFrame, frameHash, _spireScanner.Episode)
            : Array.Empty<int>();
        if (!scan.Preview)
        {
            await TrackSkippedCardRewardsAsync(scan.Decision, scan.LocalSeat, frameHash, trained != null ? _masks : null);
        }
        if (trainedBans.Length > 0 && scan.Decision.Context is CardRewardContext { Reward: { } opened } && SkippedCardRewards.ContainsKey(opened))
        {
            // The reward screen decides about another visit; on the pack itself skipping stays possible, or a look would cost a card.
            trainedBans = _masks!.CardPackBans(parsedFrame);
        }
        List<int> extraBans = trained != null
            ? LoopBans(scan.Decision, scan.LocalSeat, frameHash)
            : BuildSpireNetExtraBans(scan.Decision, run, localPlayer, scan.LocalSeat, frameHash);
        // Co-op shared vote screens (Map, Shared Event, Treasure Relic) legitimately revisit hashes as
        // teammates change votes while waiting, so never record or ban them in the menu cycle guard.
        int[] bannedActions = trained != null || scan.Preview || isSharedCoopVote
            ? SpireNetCycleGuard.FilterExtraBans(trainedBans.Concat(extraBans).ToList(), parsedFrame.NActions)
            : SpireCycleGuard.Observe(
                frameHash,
                roomKey,
                parsedFrame.InCombat,
                parsedFrame.Kind,
                parsedFrame.NActions,
                extraBans);
        SpireNetPrediction? pred;
        double inferMs;
        if (!SpirePredictionCache.TryGet(activeSnm, frameHash, bannedActions, out pred, out inferMs))
        {
            try
            {
                var sw = Stopwatch.StartNew();
                pred = await Task.Run(() => activeSnm.Predict(parsedFrame, bannedActions));
                sw.Stop();
                inferMs = sw.Elapsed.TotalMilliseconds;
            }
            catch (Exception ex)
            {
                _overlay?.UpdateHeader(_mode, delaySec, $"SpireNet err: {ex.Message}");
                return true;
            }
            SpirePredictionCache.Store(activeSnm, frameHash, bannedActions, pred, inferMs);
        }

        // Strict SL/reload generation check after async inference: never dispatch a pre-SL prediction
        // onto a newly loaded run, combat, or room (including co-op teammate-triggered SL).
        if (_mode == AiModMode.Off
            || IsSaveLoadOrTransitionNow(
                genBefore.RunToken,
                genBefore.Episode,
                genBefore.CombatToken,
                genBefore.RoomToken,
                genBefore.TotalFloor))
        {
            return true;
        }

        long nowMs = clock.ElapsedMilliseconds;
        SpireNetPrediction displayPred = pred;
        string bannerText = _pauseBanner;
        bool bannerIsError = true;

        if (trained == null)
        {
            displayPred = TryApplySafePoisonLethalOverride(scan.Decision, parsedFrame, run, scan.LocalSeat, displayPred);
        }

        if (unknownCards.Length > 0 && !(bannerIsError && bannerText.Length > 0))
        {
            string warning = strings.WarnUnknownCards(unknownCards);
            bannerText = bannerText.Length > 0 ? $"{bannerText}\n{warning}" : warning;
            bannerIsError = false;
        }
        (bannerText, bannerIsError) = WithModeWarning(run, strings, bannerText, bannerIsError);

        if (!scan.Preview)
        {
            TrackShopRemoval(scan.Decision, displayPred.BestAction, frameHash);
        }

        // Let the HUD's Tags+ toggle control floating probability badges in all active modes (Advisor, AutoCombat, FullAuto).
        bool showBadges = true;
        int totalFloor = run.TotalFloor;
        int maxHp = localPlayer.Creature.MaxHp;

        long hudStart = Stopwatch.GetTimestamp();
        _displayedState = frameHash;
        _overlay?.UpdateHeader(_mode, delaySec, string.Empty);
        _overlay?.UpdateSpireNetRecommendations(
            scan.Decision,
            WithNeutralFigures(displayPred, neutral),
            totalFloor,
            maxHp,
            scan.PlayerCount,
            inferMs,
            _activeSnmTag,
            bannerText,
            showBadges,
            bannerIsError,
            localSeat: scan.LocalSeat,
            stateKey: neutral?.State ?? frameHash,
            forecast: neutral?.Forecast,
            preview: scan.Preview);
        TickTimings.Record(TickStage.Hud, hudStart);

        bool stepNow = _stepOnceRequested;
        int manualIdx = _pendingManualActionId;
        int chosen = displayPred.BestAction;
        if (stepNow && manualIdx >= 0)
        {
            // A second click that comes late must not play the same row of the next screen.
            if (frameHash == _pendingManualState && manualIdx < scan.Decision.Actions.Count
                && scan.Decision.Actions[manualIdx].Seat == scan.LocalSeat)
            {
                chosen = manualIdx;
            }
            else
            {
                _stepOnceRequested = false;
                _pendingManualActionId = -1;
                stepNow = false;
            }
        }

        bool isDup = frameHash == _lastSpireDispatchedHash
            && chosen == _lastSpireDispatchedAction
            && (nowMs - _lastSpireDispatchedAtMs) < 1500;
        bool waitAfterVote = chosen >= 0 && chosen < scan.Decision.Actions.Count
            && ActionQueueActivityClassifier.ShouldWaitAfterLocalCoopVote(
                isMultiplayer,
                IsCoopVoteAction(scan.Decision, chosen),
                HasLocalSeatVoted(scan.Decision, scan.LocalSeat),
                manualStepRequested: stepNow);
        bool looked = LookedLongEnough(scan.Decision, isInCombatDecision, single: false, actionTimer, delaySec);
        bool allowAutoDispatch = shouldAutoAct
            && !waitAfterVote
            && !SaveLoadTracker.IsInSettleGrace(nowMs)
            && looked
            && !isDup;

        if (chosen >= 0
            && !scan.Preview
            && chosen < scan.Decision.Actions.Count
            && scan.Decision.Actions[chosen].Seat == scan.LocalSeat
            && (stepNow || allowAutoDispatch))
        {
            _stepOnceRequested = false;
            _pendingManualActionId = -1;
            actionTimer.Restart();
            _lastSpireDispatchedHash = frameHash;
            _lastSpireDispatchedAction = chosen;
            _lastSpireDispatchedAtMs = nowMs;
            if (trained != null)
            {
                _masks!.Record(parsedFrame, chosen);
                _maskDispatches++;
            }
            else if (!isSharedCoopVote)
            {
                SpireCycleGuard.RecordDispatched(frameHash, chosen, parsedFrame.InCombat, parsedFrame.Kind);
            }
            if (scan.Decision.Kind == DecisionKind.Shop
                && scan.Decision.Actions[chosen].Verb == Verb.ChooseOption
                && scan.Decision.Actions[chosen].Source.Kind == RefKind.ShopEntry
                && scan.Decision.Actions[chosen].Source.ShopEntry is MerchantPotionEntry { Model: { } boughtPot })
            {
                ShopPotionTracker.RecordPendingPurchase(SnapshotOwnedPotions(localPlayer), boughtPot.Id.Entry);
            }
            await ExecuteSpireNetActionAsync(scan.Decision, chosen, scan.LocalSeat, genBefore);
        }

        return true;
    }

    private static bool IsCoopSharedVoteDecision(Decision decision, bool isMultiplayer)
    {
        if (!isMultiplayer)
        {
            return false;
        }
        return decision.Kind switch
        {
            DecisionKind.Map => true,
            DecisionKind.Event => decision.Context is EventContext { IsShared: true, Finished: false },
            DecisionKind.Treasure => decision.Context is TreasureContext { Finished: false, Relics.Count: > 0 },
            _ => false,
        };
    }

    private static bool IsCoopVoteAction(Decision decision, int actionIndex)
    {
        if (actionIndex < 0 || actionIndex >= decision.Actions.Count)
        {
            return false;
        }
        LegalAction a = decision.Actions[actionIndex];
        return decision.Kind switch
        {
            DecisionKind.Map => a.Verb == Verb.Travel && a.Source.Kind == RefKind.MapPoint,
            DecisionKind.Event => a.Verb == Verb.ChooseOption
                && a.Source.Kind == RefKind.EventOption
                && decision.Context is EventContext { IsShared: true, Finished: false },
            DecisionKind.Treasure => a.Verb == Verb.ChooseOption
                && a.Source.Kind == RefKind.TreasureRelic
                && decision.Context is TreasureContext { Finished: false, Relics.Count: > 0 },
            _ => false,
        };
    }

    private static bool HasLocalSeatVoted(Decision decision, int localSeat)
    {
        if (localSeat < 0)
        {
            return false;
        }
        return decision.Kind switch
        {
            DecisionKind.Map => decision.Context is MapContext mc
                && localSeat < mc.SeatVotes.Count
                && mc.SeatVotes[localSeat] != null,
            DecisionKind.Event => decision.Context is EventContext { IsShared: true, Finished: false } ec
                && localSeat < ec.SeatVotes.Count
                && ec.SeatVotes[localSeat] >= 0,
            DecisionKind.Treasure => decision.Context is TreasureContext { Finished: false, Relics.Count: > 0 } tc
                && localSeat < tc.SeatVotes.Count
                && tc.SeatVotes[localSeat] >= 0,
            _ => false,
        };
    }

    private static (string Text, bool IsError) WithModeWarning(RunState run, HudStrings strings, string banner, bool isError)
    {
        // The networks play Dread and Standard; a custom run can report either mode.
        bool trained = run.GameMode is GameMode.Standard or GameMode.Dread && !run.IsCustomGame;
        bool multiplayer = run.Players.Count > 1;
        _overlay?.SetRoughWin(multiplayer || run.GameMode != GameMode.Dread, multiplayer);
        if (trained || (isError && banner.Length > 0))
        {
            return (banner, isError);
        }
        string warning = strings.WarnNonStandardMode;
        return (banner.Length > 0 ? $"{banner}\n{warning}" : warning, false);
    }

    private static async Task ExecuteSpireNetActionAsync(Decision decision, int actionIndex, int localSeat, SaveLoadSnapshot genBefore)
    {
        if (actionIndex < 0 || actionIndex >= decision.Actions.Count)
        {
            return;
        }
        LegalAction action = decision.Actions[actionIndex];
        if (action.Seat != localSeat)
        {
            // Hard safety invariant: never execute a remote teammate's action on the local client.
            return;
        }

        _isExecuting = true;
        try
        {
            bool ok = await Assist.Perform(decision.Kind, action, decision.Context);
            Assist.DismissStuckHoverTips(releaseFocus: true);
            if (ok)
            {
                CircuitBreaker.RecordSuccess();
                _pauseBanner = string.Empty;
            }
            else if (IsSaveLoadOrTransitionNow(
                genBefore.RunToken,
                genBefore.Episode,
                genBefore.CombatToken,
                genBefore.RoomToken,
                genBefore.TotalFloor))
            {
                GD.Print($"[Sts2SpireSpirit] Ignored transient action failure during SL/reload ({decision.Kind} {action.Verb})");
            }
            else
            {
                HandleSpireNetFailure($"Action failed ({decision.Kind} {action.Verb})");
            }
        }
        catch (Exception ex)
        {
            if (IsSaveLoadOrTransitionNow(
                genBefore.RunToken,
                genBefore.Episode,
                genBefore.CombatToken,
                genBefore.RoomToken,
                genBefore.TotalFloor))
            {
                GD.Print($"[Sts2SpireSpirit] Ignored transient action exception during SL/reload: {ex.Message}");
            }
            else
            {
                GD.PrintErr($"[Sts2SpireSpirit] SpireNet action {actionIndex} threw: {ex.Message}");
                HandleSpireNetFailure(ex.Message);
            }
        }
        finally
        {
            _isExecuting = false;
        }
    }

    private static void HandleSpireNetFailure(string message)
    {
        if (CircuitBreaker.RecordFailure(message))
        {
            if (_mode is AiModMode.AutoCombat or AiModMode.AutoFullRun)
            {
                SaveLoadTracker.RecordAutoPause((int)_mode);
                _mode = AiModMode.Advisor;
            }
            _pauseBanner = HudLocalization.Current.StatusAutoPaused(MaxConsecutiveFailures, message);
            GD.PrintErr($"[Sts2SpireSpirit] {_pauseBanner}");
        }
    }

    private static Player? ResolveLocalPlayer(RunState runState)
    {
        if (LocalContext.NetId.HasValue)
        {
            Player? me = runState.GetPlayer(LocalContext.NetId.Value);
            if (me != null)
            {
                return me;
            }
        }
        return runState.Players.FirstOrDefault();
    }

    /// <summary>
    /// Screens that ask nothing and only wait for a click: tutorials, the cards Pandora's Box has made, the lines of an
    /// Ancient. Whatever else lies on top was opened by the player and is left alone.
    /// </summary>
    private static bool TryAdvanceNonDecisionUi(long nowMs, bool atOnce) => ActiveScreenContext.Instance.GetCurrentScreen() switch
    {
        NFtue => Assist.TryDismissFtueModal(),
        NSimpleCardsViewScreen cards => TryConfirmShownCards(cards, nowMs, atOnce),
        NEventRoom room => TryAdvanceDialogue(room),
        _ => false,
    };

    // The new cards stay in view for a moment, however fast the automatic play is set.
    private static bool TryConfirmShownCards(NSimpleCardsViewScreen screen, long nowMs, bool atOnce)
    {
        if (_shownCards != screen.GetInstanceId())
        {
            _shownCards = screen.GetInstanceId();
            _shownCardsSinceMs = nowMs;
        }
        NButton? confirm = screen.GetNodeOrNull<NButton>("ConfirmButton");
        if ((!atOnce && nowMs - _shownCardsSinceMs < ShownCardsMs) || confirm is not { IsEnabled: true } || !confirm.IsVisibleInTree())
        {
            return false;
        }
        confirm.ForceClick();
        return true;
    }

    private static bool TryAdvanceDialogue(NEventRoom room)
    {
        if (room.Layout is not NAncientEventLayout ancientLayout || !GodotObject.IsInstanceValid(ancientLayout))
        {
            return false;
        }

        var buttons = new List<NEventOptionButton>();
        FindAllNodes(ancientLayout, buttons);
        foreach (NEventOptionButton btn in buttons)
        {
            if (btn.IsVisibleInTree() && btn.IsEnabled && !btn.Option.IsLocked)
            {
                return false;
            }
        }

        NButton? dialogueHitbox = ancientLayout.GetNodeOrNull<NButton>("%DialogueHitbox");
        if (dialogueHitbox != null && dialogueHitbox.Visible && dialogueHitbox.IsEnabled)
        {
            dialogueHitbox.EmitSignal(NClickableControl.SignalName.Released, dialogueHitbox);
            return true;
        }

        return false;
    }

    // The loop tries again a few times a second; one trace of each failure is enough.
    private static void LogOnce(string what, Exception ex)
    {
        string trace = ex.ToString();
        if (trace != _lastLoopError)
        {
            _lastLoopError = trace;
            GD.PrintErr($"[Sts2SpireSpirit] {what}: {trace}");
        }
    }

    private static void FindAllNodes<T>(Node node, List<T> found) where T : Node
    {
        if (!GodotObject.IsInstanceValid(node))
        {
            return;
        }
        if (node is T item)
        {
            found.Add(item);
        }
        foreach (Node child in node.GetChildren())
        {
            FindAllNodes(child, found);
        }
    }
}
