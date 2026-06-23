// Decompiled with JetBrains decompiler
// Type: MegaCrit.Sts2.Core.Combat.CombatManager
// Assembly: sts2, Version=0.1.0.0, Culture=neutral, PublicKeyToken=null
// MVID: 97F10687-C306-4798-AB75-8B9F23F34DFB
// Assembly location: C:\SSD GAMES\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll
// XML documentation location: C:\SSD GAMES\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.xml

using Godot;
using MegaCrit.Sts2.Core.Achievements;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

#nullable enable
namespace MegaCrit.Sts2.Core.Combat;

public class CombatManager
{
  public const int baseHandDrawCount = 5;
  private readonly Lock _playerReadyLock = new Lock();
  private readonly HashSet<Player> _playersReadyToEndTurn = new HashSet<Player>();
  private readonly HashSet<Player> _playersReadyToBeginEnemyTurn = new HashSet<Player>();
  private readonly List<Player> _playersTakingExtraTurn = new List<Player>();
  /// <summary>
  /// True while <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.StartTurn(System.Func{System.Threading.Tasks.Task})" /> is setting up the player turn but has not yet moved to the Play phase.
  /// Guarded by <see cref="F:MegaCrit.Sts2.Core.Combat.CombatManager._playerReadyLock" />.
  /// </summary>
  private bool _inPlayerTurnSetup;
  /// <summary>
  /// If a card ends the turn while <see cref="F:MegaCrit.Sts2.Core.Combat.CombatManager._inPlayerTurnSetup" /> is true (e.g. Void Form auto-played by
  /// Whispering Earring during the AutoPrePlay phase), the end-of-turn transition is stored in this field and run
  /// only once <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.StartTurn(System.Func{System.Threading.Tasks.Task})" /> has caused us to move to the Play phase, so it never runs concurrently with
  /// the end of StartTurn (this would be a race condition, and could leave the turn-transition sequence stuck
  /// mid-way, never advancing to the next turn).
  /// A normal end-turn happens after the Play phase has started, so it is never deferred.
  /// Guarded by <see cref="F:MegaCrit.Sts2.Core.Combat.CombatManager._playerReadyLock" />.
  /// </summary>
  private Func<Task>? _deferredEndTurnTransition;
  private CombatState? _state;
  private CancellationTokenSource? _combatCts;
  private CombatManager.PendingLossState? _pendingLoss;
  /// <summary>
  /// Set to true when the player should not be able to interact with their hand or any potions.
  /// </summary>
  private bool _playerActionsDisabled;
  private readonly Dictionary<Player, int> _cardOrPotionEffectDepth = new Dictionary<Player, int>();

  public static CombatManager Instance { get; } = new CombatManager();

  /// <summary>
  /// Fired after combat is set up.
  /// Note that this happens a little bit before combat actually begins.
  /// </summary>
  public event Action<CombatState>? CombatSetUp;

  /// <summary>Fired when combat ends.</summary>
  public event Action<CombatRoom>? CombatEnded;

  /// <summary>Fired when combat is won.</summary>
  public event Action<CombatRoom>? CombatWon;

  /// <summary>
  /// Fired whenever the arrangement of creatures in the combat changes. Specifically, when:
  /// * A creature is added.
  /// * A creature is removed.
  /// * A creature's position changes.
  /// </summary>
  public event Action<CombatState>? CreaturesChanged;

  /// <summary>Fired whenever a new turn starts.</summary>
  public event Action<CombatState>? TurnStarted;

  /// <summary>Fired whenever a turn ends.</summary>
  public event Action<CombatState>? TurnEnded;

  /// <summary>
  /// Fired whenever a player ends their turn. Remember that, in multiplayer, this is not the same as switching to the
  /// enemy's turn.
  /// </summary>
  public event Action<Player, bool>? PlayerEndedTurn;

  /// <summary>Fired whenever a player un-does the end of their turn.</summary>
  public event Action<Player>? PlayerUnendedTurn;

  /// <summary>
  /// Fired when all players have fully committed to ending turn and all player actions are done (including end of turn
  /// hooks like Well-Laid Plans), but before the player hand flush.
  /// </summary>
  public event Action<CombatState>? AboutToSwitchToEnemyTurn;

  /// <summary>
  /// Fired when the local player's actions become disabled or enabled.
  /// </summary>
  public event Action<CombatState>? PlayerActionsDisabledChanged;

  private CancellationToken CombatCt
  {
    get
    {
      CancellationTokenSource combatCts = this._combatCts;
      return combatCts == null ? new CancellationToken() : combatCts.Token;
    }
  }

  /// <summary>
  /// WARNING: ONLY USE THIS IN TESTS!
  /// See <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.DebugForceTopCardOnNextShuffle(MegaCrit.Sts2.Core.Models.CardModel)" />.
  /// </summary>
  public CardModel? DebugForcedTopCardOnNextShuffle { get; private set; }

  /// <summary>THIS IS TEMPORARY AND SHOULD ONLY BE USED IN TESTS</summary>
  /// <returns></returns>
  public CombatState? DebugOnlyGetState() => this._state;

  public bool IsPaused { get; private set; }

  public bool PlayerActionsDisabled
  {
    get => this._playerActionsDisabled;
    private set
    {
      if (this._playerActionsDisabled == value)
        return;
      this._playerActionsDisabled = value;
      Action<CombatState> actionsDisabledChanged = this.PlayerActionsDisabledChanged;
      if (actionsDisabledChanged == null)
        return;
      actionsDisabledChanged(this._state);
    }
  }

  /// <summary>
  /// The list of players in the current turn that are taking an extra turn.
  /// Normally empty; only non-empty if there are players that used extra-turn-taking effects like
  /// <see cref="T:MegaCrit.Sts2.Core.Models.Relics.PaelsEye" />.
  /// Returns a snapshot copy for thread safety.
  /// </summary>
  public IReadOnlyList<Player> PlayersTakingExtraTurn
  {
    get
    {
      lock (this._playerReadyLock)
        return (IReadOnlyList<Player>) this._playersTakingExtraTurn.ToList<Player>();
    }
  }

  /// <summary>
  /// Sets <see cref="P:MegaCrit.Sts2.Core.Entities.Players.PlayerCombatState.Phase" /> to the same value for all players.
  /// </summary>
  private void SetPhaseForAllPlayers(PlayerTurnPhase phase)
  {
    if (this._state == null)
      return;
    foreach (Player player in (IEnumerable<Player>) this._state.Players)
    {
      if (player.PlayerCombatState != null)
        player.PlayerCombatState.Phase = phase;
    }
  }

  /// <summary>
  /// True when the enemy turn has started (TurnStarted has fired for the enemy side).
  /// Set right before TurnStarted fires for enemy turns, cleared when switching to player turn.
  /// </summary>
  public bool IsEnemyTurnStarted { get; private set; }

  /// <summary>
  /// Set to true in the time between when all players are ready to begin the enemy turn and when the enemy turn begins.
  /// </summary>
  public bool EndingPlayerTurnPhaseTwo { get; private set; }

  /// <summary>
  /// Set to true in the time during phase one of the end of the player's turn.
  /// </summary>
  public bool EndingPlayerTurnPhaseOne { get; private set; }

  public CombatStateTracker StateTracker { get; }

  public CombatHistory History { get; }

  /// <summary>
  /// Is the combat currently in progress?
  /// True when the combat is done being initialized and has fully started.
  /// False when:
  /// * The combat is first being initialized.
  /// * The combat is ending (the last monster has been killed).
  /// * We're in a non-combat room.
  /// </summary>
  public bool IsInProgress { get; private set; }

  /// <summary>
  /// Is a new combat currently being set up?
  /// True from the start of <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.SetUpCombat(MegaCrit.Sts2.Core.Combat.CombatState)" /> until <see cref="P:MegaCrit.Sts2.Core.Combat.CombatManager.IsInProgress" /> flips true in
  /// <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.StartCombatInternal" />. During this window <see cref="P:MegaCrit.Sts2.Core.Combat.CombatManager.IsInProgress" /> is still false, so it lets
  /// callers distinguish "combat is starting" (where combat hooks that run during setup, like the initial deck
  /// shuffle, must still fire) from "combat is over or ending".
  /// </summary>
  public bool IsStarting { get; private set; }

  /// <summary>
  /// True while a <see cref="M:MegaCrit.Sts2.Core.Models.CardModel.OnPlay(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext,MegaCrit.Sts2.Core.Entities.Cards.CardPlay)" /> or a <see cref="M:MegaCrit.Sts2.Core.Models.PotionModel.OnUse(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext,MegaCrit.Sts2.Core.Entities.Creatures.Creature)" /> effect body is currently
  /// executing for <paramref name="player" />, including nested auto-plays (e.g. a Sly card auto-played when
  /// discarded). Used to avoid premature hand-empty triggers while that player's effect is mid-resolution.
  /// </summary>
  public bool IsExecutingCardOrPotionEffect(Player player)
  {
    return this._cardOrPotionEffectDepth.GetValueOrDefault<Player, int>(player) > 0;
  }

  /// <summary>
  /// Marks the start of a <see cref="M:MegaCrit.Sts2.Core.Models.CardModel.OnPlay(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext,MegaCrit.Sts2.Core.Entities.Cards.CardPlay)" /> or <see cref="M:MegaCrit.Sts2.Core.Models.PotionModel.OnUse(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext,MegaCrit.Sts2.Core.Entities.Creatures.Creature)" /> effect body for
  /// <paramref name="player" />, incrementing their effect-nesting depth. Must be paired with a
  /// <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.EndCardOrPotionEffect(MegaCrit.Sts2.Core.Entities.Players.Player)" /> in a finally block so the depth stays balanced even if the effect throws or
  /// the player dies mid-play.
  /// </summary>
  public void BeginCardOrPotionEffect(Player player)
  {
    this._cardOrPotionEffectDepth[player] = this._cardOrPotionEffectDepth.GetValueOrDefault<Player, int>(player) + 1;
  }

  /// <summary>
  /// Marks the end of a <see cref="M:MegaCrit.Sts2.Core.Models.CardModel.OnPlay(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext,MegaCrit.Sts2.Core.Entities.Cards.CardPlay)" /> or <see cref="M:MegaCrit.Sts2.Core.Models.PotionModel.OnUse(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext,MegaCrit.Sts2.Core.Entities.Creatures.Creature)" /> effect body for
  /// <paramref name="player" />, decrementing their effect-nesting depth (and removing the entry once it reaches
  /// zero). Pairs with <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.BeginCardOrPotionEffect(MegaCrit.Sts2.Core.Entities.Players.Player)" />; call it from a finally block.
  /// </summary>
  public void EndCardOrPotionEffect(Player player)
  {
    int num = this._cardOrPotionEffectDepth.GetValueOrDefault<Player, int>(player) - 1;
    if (num <= 0)
      this._cardOrPotionEffectDepth.Remove(player);
    else
      this._cardOrPotionEffectDepth[player] = num;
  }

  /// <summary>
  /// Is combat about to end due to player death?
  /// True when LoseCombat() has been called but the loss hasn't been processed yet.
  /// This allows effects to bail out early while still letting the current action complete.
  /// </summary>
  public bool IsAboutToLose => this._pendingLoss != (CombatManager.PendingLossState) null;

  /// <summary>
  /// Is the combat in the process of ending (but still in progress)?
  /// True when combat is in progress but all the enemies are dead, and there is nothing stopping combat from ending
  /// (e.g. Phrog Parasite spawning in new enemies).
  /// Also true when a pending loss is waiting to be processed.
  /// False when
  /// * Combat is in progress and 1+ primary enemies are still alive.
  /// * Combat is not in progress.
  /// </summary>
  public bool IsEnding
  {
    get
    {
      return this.IsInProgress && (this._pendingLoss != (CombatManager.PendingLossState) null || (this._state == null || !this._state.Enemies.Any<Creature>((Func<Creature, bool>) (e => e != null && e.IsAlive && e.IsPrimaryEnemy))) && !Hook.ShouldStopCombatFromEnding((ICombatState) this._state));
    }
  }

  /// <summary>
  /// Has this combat ended (or is it in the process of ending)?
  /// When you want to skip/cancel an effect because combat is not in progress, you should usually use this instead of
  /// <see cref="P:MegaCrit.Sts2.Core.Combat.CombatManager.IsEnding" /> or !<see cref="P:MegaCrit.Sts2.Core.Combat.CombatManager.IsInProgress" />, because they can return unexpected results at certain
  /// boundary points.
  /// </summary>
  public bool IsOverOrEnding => this.IsEnding || !this.IsInProgress;

  private CombatManager()
  {
    this.History = new CombatHistory();
    this.StateTracker = new CombatStateTracker(this);
  }

  public void SetUpCombat(CombatState state)
  {
    if (this._state != null)
      throw new InvalidOperationException("Make sure to reset the combat before setting up a new one.");
    this.IsStarting = true;
    this._state = state;
    this._state.MultiplayerScalingModel?.OnCombatEntered(this._state);
    this.StateTracker.SetState(state);
    lock (this._playerReadyLock)
      this._playersTakingExtraTurn.Clear();
    foreach (Player player in (IEnumerable<Player>) state.Players)
      player.ResetCombatState();
    foreach (Player player in (IEnumerable<Player>) state.Players)
      player.PopulateCombatState(player.RunState.Rng.Shuffle, state);
    NetCombatCardDb.Instance.StartCombat(state.Players);
    foreach (Creature creature in (IEnumerable<Creature>) state.Creatures)
      this.AddCreature(creature);
    Action<CombatState> combatSetUp = this.CombatSetUp;
    if (combatSetUp == null)
      return;
    combatSetUp(state);
  }

  public void AfterCombatRoomLoaded()
  {
    this._combatCts?.Cancel();
    this._combatCts = new CancellationTokenSource();
    TaskHelper.RunSafely(this.StartCombatInternal());
  }

  public async Task StartCombatInternal()
  {
    await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
    if (this._state.Encounter.HasBgm)
      NRunMusicController.Instance?.PlayCustomMusic(this._state.Encounter.CustomBgm);
    foreach (Creature creature in (IEnumerable<Creature>) this._state.Creatures)
    {
      await this.AfterCreatureAdded(creature);
      this.CombatCt.ThrowIfCancellationRequested();
    }
    RunManager.Instance.ActionExecutor.Pause();
    RunManager.Instance.ActionQueueSynchronizer.SetCombatState(ActionSynchronizerCombatState.NotPlayPhase);
    this.IsInProgress = true;
    this.IsStarting = false;
    await Hook.BeforeCombatStart(this._state.RunState, (ICombatState) this._state);
    CancellationToken cancellationToken = this.CombatCt;
    cancellationToken.ThrowIfCancellationRequested();
    NRunMusicController.Instance?.UpdateTrack();
    NCombatRulesFtue ftue = (NCombatRulesFtue) null;
    if (SaveManager.Instance.SeenFtue("combat_rules_ftue"))
    {
      NCombatRoom instance = NCombatRoom.Instance;
      if (instance != null)
        instance.AddChildSafely((Node) NCombatStartBanner.Create());
    }
    else
    {
      ftue = NCombatRulesFtue.Create();
      NModalContainer.Instance?.Add((Node) ftue, false);
    }
    cancellationToken = new CancellationToken();
    await Cmd.CustomScaledWait(0.5f, 1f, cancellationToken: cancellationToken);
    cancellationToken = this.CombatCt;
    cancellationToken.ThrowIfCancellationRequested();
    await this.StartTurn();
    NCombatRulesFtue ncombatRulesFtue = ftue;
    if (ncombatRulesFtue == null)
    {
      ftue = (NCombatRulesFtue) null;
    }
    else
    {
      ncombatRulesFtue.Start();
      ftue = (NCombatRulesFtue) null;
    }
  }

  private async Task StartTurn(Func<Task>? actionDuringEnemyTurn = null)
  {
    List<Creature> creaturesStartingTurn;
    List<Player> playersStartingTurn;
    List<(HookPlayerChoiceContext, Task)> setupPlayerTurnContext;
    if (!this.IsInProgress)
    {
      creaturesStartingTurn = (List<Creature>) null;
      playersStartingTurn = (List<Player>) null;
      setupPlayerTurnContext = (List<(HookPlayerChoiceContext, Task)>) null;
    }
    else
    {
      this.CombatCt.ThrowIfCancellationRequested();
      this.SetPhaseForAllPlayers(PlayerTurnPhase.None);
      bool isExtraPlayerTurn;
      lock (this._playerReadyLock)
      {
        isExtraPlayerTurn = this._playersTakingExtraTurn.Count > 0;
        CombatState state1 = this._state;
        // ISSUE: explicit non-virtual call
        if (((state1 != null ? (__nonvirtual (state1.CurrentSide) == CombatSide.Player ? 1 : 0) : 0) & (isExtraPlayerTurn ? 1 : 0)) != 0)
        {
          creaturesStartingTurn = this._playersTakingExtraTurn.Select<Player, Creature>((Func<Player, Creature>) (p => p.Creature)).ToList<Creature>();
          playersStartingTurn = this._playersTakingExtraTurn.ToList<Player>();
        }
        else
        {
          CombatState state2 = this._state;
          // ISSUE: explicit non-virtual call
          creaturesStartingTurn = (state2 != null ? __nonvirtual (state2.CreaturesOnCurrentSide).ToList<Creature>() : (List<Creature>) null) ?? new List<Creature>();
          CombatState state3 = this._state;
          List<Player> playerList;
          // ISSUE: explicit non-virtual call
          if ((state3 != null ? (__nonvirtual (state3.CurrentSide) == CombatSide.Player ? 1 : 0) : 0) == 0)
          {
            playerList = new List<Player>();
          }
          else
          {
            CombatState state4 = this._state;
            // ISSUE: explicit non-virtual call
            playerList = (state4 != null ? __nonvirtual (state4.Players).ToList<Player>() : (List<Player>) null) ?? new List<Player>();
          }
          playersStartingTurn = playerList;
        }
      }
      foreach (Creature creature in creaturesStartingTurn)
      {
        if (this._state != null)
          creature.BeforeTurnStart(this._state.CurrentSide);
      }
      CancellationToken cancellationToken;
      if (this._state != null)
      {
        await Hook.BeforeSideTurnStart((ICombatState) this._state, this._state.CurrentSide, (IReadOnlyList<Creature>) creaturesStartingTurn);
        cancellationToken = this.CombatCt;
        cancellationToken.ThrowIfCancellationRequested();
      }
      CombatState state5 = this._state;
      // ISSUE: explicit non-virtual call
      if ((state5 != null ? (__nonvirtual (state5.CurrentSide) == CombatSide.Player ? 1 : 0) : 0) != 0)
      {
        this.SetPhaseForAllPlayers(PlayerTurnPhase.Start);
        this.PlayerActionsDisabled = false;
        lock (this._playerReadyLock)
        {
          this._playersReadyToEndTurn.Clear();
          this._playersReadyToBeginEnemyTurn.Clear();
          this._inPlayerTurnSetup = true;
          this._deferredEndTurnTransition = (Func<Task>) null;
        }
        int roundNumber = LocalContext.GetMe((IEnumerable<Player>) playersStartingTurn)?.PlayerCombatState?.TurnNumber ?? -1;
        if (roundNumber > 1)
        {
          NCombatRoom instance = NCombatRoom.Instance;
          if (instance != null)
            instance.AddChildSafely((Node) NPlayerTurnBanner.Create(roundNumber));
        }
        if (!isExtraPlayerTurn)
        {
          foreach (Creature enemy in (IEnumerable<Creature>) this._state.Enemies)
            enemy.PrepareForNextTurn((IEnumerable<Creature>) this._state.PlayerCreatures);
        }
      }
      else
      {
        NCombatRoom instance = NCombatRoom.Instance;
        if (instance != null)
          instance.AddChildSafely((Node) NEnemyTurnBanner.Create());
      }
      cancellationToken = new CancellationToken();
      await Cmd.CustomScaledWait(0.5f, 0.8f, cancellationToken: cancellationToken);
      cancellationToken = this.CombatCt;
      cancellationToken.ThrowIfCancellationRequested();
      foreach (Creature creature in creaturesStartingTurn)
      {
        if (this._state != null)
        {
          await creature.AfterTurnStart(this._state.CurrentSide);
          cancellationToken = this.CombatCt;
          cancellationToken.ThrowIfCancellationRequested();
        }
      }
      foreach (Creature creature in creaturesStartingTurn)
      {
        if (this._state != null)
        {
          await Hook.AfterBlockCleared((ICombatState) this._state, creature);
          this.CombatCt.ThrowIfCancellationRequested();
        }
      }
      setupPlayerTurnContext = new List<(HookPlayerChoiceContext, Task)>();
      foreach (Player player in playersStartingTurn)
      {
        if (LocalContext.NetId.HasValue)
        {
          HookPlayerChoiceContext playerChoiceContext = new HookPlayerChoiceContext(player, LocalContext.NetId.Value, GameActionType.CombatPlayPhaseOnly);
          Task task = this.SetupPlayerTurn(player, playerChoiceContext);
          int num = await playerChoiceContext.WaitForPauseOrCompletionWithoutAssigningTask(task) ? 1 : 0;
          this.CombatCt.ThrowIfCancellationRequested();
          setupPlayerTurnContext.Add((playerChoiceContext, task));
          playerChoiceContext = (HookPlayerChoiceContext) null;
          task = (Task) null;
        }
      }
      CancellationToken combatCt;
      if (this._state != null)
      {
        await Hook.AfterSideTurnStart((ICombatState) this._state, this._state.CurrentSide, (IReadOnlyList<Creature>) creaturesStartingTurn);
        combatCt = this.CombatCt;
        combatCt.ThrowIfCancellationRequested();
      }
      CombatState state6 = this._state;
      // ISSUE: explicit non-virtual call
      if ((state6 != null ? (__nonvirtual (state6.CurrentSide) == CombatSide.Player ? 1 : 0) : 0) != 0)
      {
        foreach (Player player in playersStartingTurn)
        {
          if (player.PlayerCombatState != null)
          {
            ulong? netId = LocalContext.NetId;
            if (netId.HasValue)
            {
              Player owner = player;
              netId = LocalContext.NetId;
              long localPlayerId = (long) netId.Value;
              HookPlayerChoiceContext choiceContext = new HookPlayerChoiceContext(owner, (ulong) localPlayerId, GameActionType.CombatPlayPhaseOnly);
              Task task = player.PlayerCombatState.OrbQueue.AfterTurnStart((PlayerChoiceContext) choiceContext);
              int num = await choiceContext.AssignTaskAndWaitForPauseOrCompletion(task) ? 1 : 0;
              combatCt = this.CombatCt;
              combatCt.ThrowIfCancellationRequested();
            }
          }
        }
        RunManager.Instance.ChecksumTracker.GenerateChecksum("After player turn start", (GameAction) null);
        if (this._state == null)
        {
          creaturesStartingTurn = (List<Creature>) null;
          playersStartingTurn = (List<Player>) null;
          setupPlayerTurnContext = (List<(HookPlayerChoiceContext, Task)>) null;
        }
        else
        {
          foreach (Player player in (IEnumerable<Player>) this._state.Players)
          {
            if (player.Creature.IsDead || !playersStartingTurn.Contains(player))
            {
              Log.Info($"Setting player {player.NetId} to ready at start of turn. IsDead: {player.Creature.IsDead}. IsStartingTurn: {playersStartingTurn.Contains(player)}");
              this.SetReadyToEndTurn(player, false);
              if (this.AllPlayersReadyToEndTurn())
              {
                this.ReleaseDeferredEndTurnTransitionIfNeeded();
                creaturesStartingTurn = (List<Creature>) null;
                playersStartingTurn = (List<Player>) null;
                setupPlayerTurnContext = (List<(HookPlayerChoiceContext, Task)>) null;
                return;
              }
            }
          }
          foreach ((Player player, (HookPlayerChoiceContext playerChoiceContext, Task setupPlayerTurnTask)) in playersStartingTurn.Zip<Player, (HookPlayerChoiceContext, Task)>((IEnumerable<(HookPlayerChoiceContext, Task)>) setupPlayerTurnContext))
          {
            if (this._state == null)
            {
              this.ReleaseDeferredEndTurnTransitionIfNeeded();
              creaturesStartingTurn = (List<Creature>) null;
              playersStartingTurn = (List<Player>) null;
              setupPlayerTurnContext = (List<(HookPlayerChoiceContext, Task)>) null;
              return;
            }
            if (!player.Creature.IsDead)
            {
              Task task = this.RunAutoPrePlayPhase(playerChoiceContext, setupPlayerTurnTask, player);
              int num = await playerChoiceContext.AssignTaskAndWaitForPauseOrCompletion(task) ? 1 : 0;
              this.CombatCt.ThrowIfCancellationRequested();
            }
          }
          int num1 = await this.CheckWinCondition() ? 1 : 0;
          this.CombatCt.ThrowIfCancellationRequested();
          if (this.IsInProgress)
          {
            RunManager.Instance.ActionExecutor.Unpause();
            RunManager.Instance.ActionQueueSynchronizer.SetCombatState(ActionSynchronizerCombatState.PlayPhase);
            this.IsEnemyTurnStarted = false;
            lock (this._playerReadyLock)
              this._inPlayerTurnSetup = false;
            Action<CombatState> turnStarted = this.TurnStarted;
            if (turnStarted != null)
              turnStarted(this._state);
          }
          this.ReleaseDeferredEndTurnTransitionIfNeeded();
          creaturesStartingTurn = (List<Creature>) null;
          playersStartingTurn = (List<Player>) null;
          setupPlayerTurnContext = (List<(HookPlayerChoiceContext, Task)>) null;
        }
      }
      else
      {
        this.IsEnemyTurnStarted = true;
        if (this._state != null)
        {
          Action<CombatState> turnStarted = this.TurnStarted;
          if (turnStarted != null)
            turnStarted(this._state);
        }
        RunManager.Instance.ChecksumTracker.GenerateChecksum("After enemy turn start", (GameAction) null);
        await this.WaitForUnpause();
        combatCt = this.CombatCt;
        combatCt.ThrowIfCancellationRequested();
        int num = await this.CheckWinCondition() ? 1 : 0;
        combatCt = this.CombatCt;
        combatCt.ThrowIfCancellationRequested();
        if (!this.IsInProgress)
        {
          creaturesStartingTurn = (List<Creature>) null;
          playersStartingTurn = (List<Player>) null;
          setupPlayerTurnContext = (List<(HookPlayerChoiceContext, Task)>) null;
        }
        else
        {
          await this.ExecuteEnemyTurn(actionDuringEnemyTurn);
          creaturesStartingTurn = (List<Creature>) null;
          playersStartingTurn = (List<Player>) null;
          setupPlayerTurnContext = (List<(HookPlayerChoiceContext, Task)>) null;
        }
      }
    }
  }

  /// <summary>
  /// Awaits the player's setup task, then runs the auto-pre-play hooks, transitioning the player's phase
  /// from <see cref="F:MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.Start" /> -&gt; <see cref="F:MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.AutoPrePlay" /> -&gt; <see cref="F:MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.Play" />.
  /// The setup await ensures a player whose setup is paused (making a <see cref="T:MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext" />)
  /// stays in <see cref="F:MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.Start" /> until their setup actually completes.
  /// </summary>
  private async Task RunAutoPrePlayPhase(
    HookPlayerChoiceContext playerChoiceContext,
    Task setupPlayerTurnTask,
    Player player)
  {
    await setupPlayerTurnTask;
    player.PlayerCombatState.Phase = PlayerTurnPhase.AutoPrePlay;
    await Hook.AfterAutoPrePlayPhaseEntered(playerChoiceContext, (ICombatState) this._state, player);
    player.PlayerCombatState.Phase = PlayerTurnPhase.Play;
  }

  /// <summary>
  /// Sets up a player's turn by resetting energy, drawing cards, and firing start-of-turn hooks.
  /// If the player's turn start executes a player choice (e.g. Mayhem plays Cosmic Indifference), then the entire
  /// sequence is paused for this player. However, other players' turn start sequences may continue, and they may
  /// play cards while this is occuring.
  /// </summary>
  /// <param name="player">The player whose turn to setup.</param>
  /// <param name="playerChoiceContext">The player choice context to pass to hooks that take it.</param>
  private async Task SetupPlayerTurn(Player player, HookPlayerChoiceContext playerChoiceContext)
  {
    CombatState state;
    if (player.Creature.IsDead)
      state = (CombatState) null;
    else if (this._state == null || player.PlayerCombatState == null)
    {
      Log.Warn($"Combat state is null. Assuming that the run has been cleaned up. (CombatState: {this._state} PlayerCombatState: {player.PlayerCombatState})");
      state = (CombatState) null;
    }
    else
    {
      state = this._state;
      if (Hook.ShouldPlayerResetEnergy((ICombatState) state, player))
      {
        SfxCmd.Play("event:/sfx/ui/gain_energy");
        player.PlayerCombatState.ResetEnergy();
      }
      else
        player.PlayerCombatState.AddMaxEnergyToCurrent();
      await Hook.AfterEnergyReset((ICombatState) state, player);
      CancellationToken combatCt = this.CombatCt;
      combatCt.ThrowIfCancellationRequested();
      await Hook.BeforeHandDraw((ICombatState) state, player, (PlayerChoiceContext) playerChoiceContext);
      combatCt = this.CombatCt;
      combatCt.ThrowIfCancellationRequested();
      IEnumerable<AbstractModel> modifiers;
      Decimal handDraw = Hook.ModifyHandDraw((ICombatState) state, player, 5M, out modifiers);
      await Hook.AfterModifyingHandDraw((ICombatState) state, modifiers);
      combatCt = this.CombatCt;
      combatCt.ThrowIfCancellationRequested();
      if (player.PlayerCombatState.TurnNumber == 1)
      {
        CardPile pile = PileType.Draw.GetPile(player);
        List<CardModel> list1 = pile.Cards.Where<CardModel>((Func<CardModel, bool>) (c =>
        {
          EnchantmentModel enchantment = c.Enchantment;
          return enchantment != null && enchantment.ShouldStartAtBottomOfDrawPile;
        })).ToList<CardModel>();
        foreach (CardModel card in list1)
          pile.MoveToBottomInternal(card);
        List<CardModel> list2 = pile.Cards.Where<CardModel>((Func<CardModel, bool>) (c => c.Keywords.Contains(CardKeyword.Innate))).Except<CardModel>((IEnumerable<CardModel>) list1).ToList<CardModel>();
        foreach (CardModel card in list2)
          pile.MoveToTopInternal(card);
        handDraw = Math.Max(handDraw, (Decimal) list2.Count);
        handDraw = Math.Min(handDraw, (Decimal) CardPile.MaxCardsInHand);
      }
      IEnumerable<CardModel> cardModels = await CardPileCmd.Draw((PlayerChoiceContext) playerChoiceContext, handDraw, player, true);
      combatCt = this.CombatCt;
      combatCt.ThrowIfCancellationRequested();
      await Hook.AfterPlayerTurnStart((ICombatState) state, (PlayerChoiceContext) playerChoiceContext, player);
      state = (CombatState) null;
    }
  }

  /// <summary>
  /// Called in EndPlayerTurnAction to indicate that the player is ready to execute end-of-turn events.
  /// </summary>
  /// <param name="player">The player that readied up.</param>
  /// <param name="canBackOut">In multiplayer, notes if the player is allowed to back out of ending their turn.</param>
  /// <param name="actionDuringEnemyTurn">Optional action to execute during the enemy turn. This is useful for tests.</param>
  public void SetReadyToEndTurn(Player player, bool canBackOut, Func<Task>? actionDuringEnemyTurn = null)
  {
    lock (this._playerReadyLock)
    {
      if (this._playersReadyToEndTurn.Contains(player))
        return;
      this._playersReadyToEndTurn.Add(player);
    }
    Action<Player, bool> playerEndedTurn = this.PlayerEndedTurn;
    if (playerEndedTurn != null)
      playerEndedTurn(player, canBackOut);
    if (!this.AllPlayersReadyToEndTurn())
      return;
    Log.Debug("All players ready to end turn");
    GameAction runningAction = RunManager.Instance.ActionExecutor.CurrentlyRunningAction;
    Func<Task> func = runningAction == null || !ActionQueueSet.IsGameActionPlayerDriven(runningAction) ? (Func<Task>) (() => this.AfterAllPlayersReadyToEndTurn(actionDuringEnemyTurn)) : (Func<Task>) (() => this.WaitForActionThenEndTurn(runningAction, actionDuringEnemyTurn));
    bool inPlayerTurnSetup;
    lock (this._playerReadyLock)
    {
      inPlayerTurnSetup = this._inPlayerTurnSetup;
      if (inPlayerTurnSetup)
        this._deferredEndTurnTransition = func;
    }
    if (inPlayerTurnSetup)
      return;
    TaskHelper.RunSafely(func());
  }

  /// <summary>
  /// Runs any end-of-turn transition that was deferred while the player turn was being set up (see
  /// <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.SetReadyToEndTurn(MegaCrit.Sts2.Core.Entities.Players.Player,System.Boolean,System.Func{System.Threading.Tasks.Task})" />). Must be called on every exit path of the player-turn setup in
  /// <see cref="M:MegaCrit.Sts2.Core.Combat.CombatManager.StartTurn(System.Func{System.Threading.Tasks.Task})" /> so a deferred transition is never dropped.
  /// </summary>
  private void ReleaseDeferredEndTurnTransitionIfNeeded()
  {
    Func<Task> endTurnTransition;
    lock (this._playerReadyLock)
    {
      this._inPlayerTurnSetup = false;
      endTurnTransition = this._deferredEndTurnTransition;
      this._deferredEndTurnTransition = (Func<Task>) null;
    }
    if (endTurnTransition == null)
      return;
    TaskHelper.RunSafely(endTurnTransition());
  }

  public void UndoReadyToEndTurn(Player player)
  {
    lock (this._playerReadyLock)
      this._playersReadyToEndTurn.Remove(player);
    if (LocalContext.IsMe(player))
      this.PlayerActionsDisabled = false;
    Action<Player> playerUnendedTurn = this.PlayerUnendedTurn;
    if (playerUnendedTurn == null)
      return;
    playerUnendedTurn(player);
  }

  /// <summary>
  /// Call this when the end turn button is pressed to disable local player actions until the start of the next turn.
  /// In multiplayer, this prevents the player from playing cards after they have ended turn.
  /// In both SP and MP, this prevents the player from playing cards before the AfterTurnStart hook has run.
  /// It's important that we do this when the end turn button is pressed, instead of when the EndTurnAction is
  /// processed, because the player might try to execute actions while the end turn action is waiting in the queue.
  /// This is a little fragile; if actions do slip through in MP, it has the potential to cause a state divergence.
  /// Revisit if needed - we might need to discard actions on the host side (which ends up being way more complicated).
  /// </summary>
  public void OnEndedTurnLocally() => this.PlayerActionsDisabled = true;

  /// <summary>
  /// Called in ReadyToBeginEnemyTurnAction to indicate that the player is ready to switch to the monster turn (or
  /// extra player turn, if necessary). Note that this is called automatically, and is not player-driven.
  /// </summary>
  /// <param name="player">The player that is ready to switch sides.</param>
  /// <param name="actionDuringEnemyTurn">Optional action to execute during the enemy turn. This is useful for tests.</param>
  public void SetReadyToBeginEnemyTurn(Player player, Func<Task>? actionDuringEnemyTurn = null)
  {
    if (!this.IsInProgress)
      Log.Error("Trying to set player ready to begin enemy turn, but combat is over!");
    bool flag;
    lock (this._playerReadyLock)
    {
      this._playersReadyToBeginEnemyTurn.Add(player);
      flag = this._playersReadyToBeginEnemyTurn.Count == this._state.Players.Count && this._state.CurrentSide == CombatSide.Player;
    }
    if (!flag && RunManager.Instance.NetService.Type != NetGameType.Singleplayer)
      return;
    TaskHelper.RunSafely(this.AfterAllPlayersReadyToBeginEnemyTurn(actionDuringEnemyTurn));
  }

  /// <returns>
  /// True if the passed player has hit the end turn button, and the next player turn has not yet begun.
  /// </returns>
  public bool IsPlayerReadyToEndTurn(Player player)
  {
    lock (this._playerReadyLock)
      return this._playersReadyToEndTurn.Contains(player);
  }

  public bool AllPlayersReadyToEndTurn()
  {
    bool flag;
    lock (this._playerReadyLock)
      flag = this._playersReadyToEndTurn.Count == this._state.Players.Count;
    if (RunManager.Instance.IsSingleplayerOrFakeMultiplayer)
      return true;
    return flag && this._state.CurrentSide == CombatSide.Player;
  }

  private async Task EndEnemyTurn()
  {
    if (!this.IsInProgress)
      return;
    this.CombatCt.ThrowIfCancellationRequested();
    if (this._state.CurrentSide != CombatSide.Enemy)
      throw new InvalidOperationException($"EndEnemyTurn called while the current side is {this._state.CurrentSide}!");
    await this.WaitForUnpause();
    CancellationToken combatCt = this.CombatCt;
    combatCt.ThrowIfCancellationRequested();
    await this.EndEnemyTurnInternal();
    combatCt = this.CombatCt;
    combatCt.ThrowIfCancellationRequested();
    int num = await this.CheckWinCondition() ? 1 : 0;
    if (this.IsEnding)
      return;
    this.SwitchSides();
    await this.WaitForUnpause();
    combatCt = this.CombatCt;
    combatCt.ThrowIfCancellationRequested();
    await this.StartTurn();
  }

  public void AddCreature(Creature creature)
  {
    if (!this._state.ContainsCreature(creature))
      throw new InvalidOperationException("CombatState must already contain creature.");
    creature.Monster?.SetUpForCombat();
    if (creature.SlotName != null)
      this._state.SortEnemiesBySlotName();
    this.StateTracker.Subscribe(creature);
    Action<CombatState> creaturesChanged = this.CreaturesChanged;
    if (creaturesChanged == null)
      return;
    creaturesChanged(this._state);
  }

  /// <summary>
  /// Called after both the Creature has been added to the room _and_ the NCreature is spawned.
  /// </summary>
  /// <param name="creature"></param>
  public async Task AfterCreatureAdded(Creature creature)
  {
    await creature.AfterAddedToRoom();
    if (!creature.IsEnemy || this._state.CurrentSide != CombatSide.Player)
      return;
    creature.Monster.RollMove(this._state.Players.Select<Player, Creature>((Func<Player, Creature>) (p => p.Creature)));
  }

  /// <summary>
  /// Check for the player's hand to be empty and run the appropriate hooks if it is.
  /// 
  /// We can't just do this check every time the hand size changes, because sometimes we're in the middle of a
  /// sequence of effects and we want to wait to check until they're all done.
  /// 
  /// For example, if we have <see cref="T:MegaCrit.Sts2.Core.Models.Relics.UnceasingTop" /> and the last card in our hand is <see cref="T:MegaCrit.Sts2.Core.Models.Cards.PommelStrike" />
  /// and we play it, we have to wait to check hand size until Pommel Strike is done being played, otherwise we'll
  /// draw two cards (one when your hand becomes "empty" immediately after Pommel Strike moves to the Play pile, and
  /// another after Pommel Strike's draw command executes).
  /// 
  /// So, instead of automatically doing this check every time the hand size changes, we manually check after a card
  /// is played, and after a potion is used, since these are the two ways a player can manually interact with combat
  /// state (besides ending turn, which should not trigger an empty hand check). If we ever add more ways, we should
  /// add this check in those too, and update this comment.
  /// </summary>
  /// <param name="choiceContext">Object that keeps context of the action this is called from.</param>
  /// <param name="player">Player whose hand we want to check.</param>
  public async Task CheckForEmptyHand(PlayerChoiceContext choiceContext, Player player)
  {
    if (!this.IsInProgress || this.IsExecutingCardOrPotionEffect(player) || PileType.Hand.GetPile(player).Cards.Any<CardModel>())
      return;
    await Hook.AfterHandEmptied((ICombatState) this._state, choiceContext, player);
  }

  /// <summary>
  /// Reset the combat manager to prepare for the next combat.
  /// </summary>
  /// <param name="graceful">Usually true. Only pass false if we're exiting the game completely.</param>
  public void Reset(bool graceful)
  {
    this._combatCts?.Cancel();
    if (graceful && this._state != null)
    {
      this.SetPhaseForAllPlayers(PlayerTurnPhase.None);
      foreach (Creature creature in this._state.Creatures.ToList<Creature>())
      {
        creature.Reset();
        this.RemoveCreature(creature);
        this._state.RemoveCreature(creature, true);
      }
      this._state = (CombatState) null;
    }
    this._pendingLoss = (CombatManager.PendingLossState) null;
    this.DebugForcedTopCardOnNextShuffle = (CardModel) null;
    this.IsInProgress = false;
    this.IsStarting = false;
    this.IsEnemyTurnStarted = false;
    this.History.Clear();
    this._cardOrPotionEffectDepth.Clear();
    RunManager.Instance.ActionQueueSynchronizer.SetCombatState(ActionSynchronizerCombatState.NotInCombat);
  }

  public async Task HandlePlayerDeath(Player player)
  {
    if (!this.IsInProgress)
      return;
    await CardPileCmd.RemoveFromCombat((IEnumerable<CardModel>) ((IEnumerable<CardPile>) new CardPile[5]
    {
      player.PlayerCombatState.Hand,
      player.PlayerCombatState.DrawPile,
      player.PlayerCombatState.DiscardPile,
      player.PlayerCombatState.ExhaustPile,
      player.PlayerCombatState.PlayPile
    }).SelectMany<CardPile, CardModel>((Func<CardPile, IEnumerable<CardModel>>) (p => (IEnumerable<CardModel>) p.Cards)).ToArray<CardModel>());
    await PlayerCmd.SetEnergy(0M, player);
    await PlayerCmd.SetStars(0M, player);
  }

  /// <summary>
  /// Marks combat as pending loss. The actual loss processing happens at the next safe point
  /// (in CheckWinCondition) to avoid race conditions where effects try to run after IsInProgress is false.
  /// </summary>
  public void LoseCombat()
  {
    if (this._pendingLoss != (CombatManager.PendingLossState) null)
      return;
    this._pendingLoss = new CombatManager.PendingLossState(this._state, (CombatRoom) this._state.RunState.CurrentRoom);
  }

  /// <summary>
  /// Processes a pending combat loss. Called from CheckWinCondition at safe points.
  /// </summary>
  private void ProcessPendingLoss()
  {
    if (this._pendingLoss == (CombatManager.PendingLossState) null)
      return;
    CombatManager.PendingLossState pendingLoss = this._pendingLoss;
    this._pendingLoss = (CombatManager.PendingLossState) null;
    this.IsInProgress = false;
    Action<CombatRoom> combatEnded = this.CombatEnded;
    if (combatEnded == null)
      return;
    combatEnded(pendingLoss.Room);
  }

  /// <summary>
  /// DO NOT CALL THIS unless you're in this class or ModelTest.
  /// </summary>
  public async Task EndCombatInternal()
  {
    CombatState combatState = this._state;
    Player localPlayer = LocalContext.GetMe((ICombatState) combatState);
    int turnsTaken = localPlayer.PlayerCombatState.TurnNumber;
    IRunState runState = combatState.RunState;
    CombatRoom room = (CombatRoom) runState.CurrentRoom;
    this.IsInProgress = false;
    this.SetPhaseForAllPlayers(PlayerTurnPhase.None);
    this.PlayerActionsDisabled = false;
    lock (this._playerReadyLock)
      this._playersTakingExtraTurn.Clear();
    foreach (Player player in (IEnumerable<Player>) combatState.Players)
      await player.ReviveBeforeCombatEnd();
    await Hook.AfterCombatEnd(runState, (ICombatState) combatState, room);
    this.History.Clear();
    room.OnCombatEnded();
    if (RunManager.Instance.NetService.Type != NetGameType.Replay)
      RunManager.Instance.WriteReplay(true);
    foreach (Player player in (IEnumerable<Player>) combatState.Players)
      player.AfterCombatEnd();
    await Hook.AfterCombatVictory(runState, (ICombatState) combatState, room);
    NHoverTipSet.Clear();
    if (runState.CurrentMapPointHistoryEntry != null)
      runState.CurrentMapPointHistoryEntry.Rooms.Last<MapPointRoomHistoryEntry>().TurnsTaken = turnsTaken;
    int num1;
    if (runState.Map.SecondBossMapPoint != null)
    {
      MapCoord? currentMapCoord = runState.CurrentMapCoord;
      MapCoord coord = runState.Map.SecondBossMapPoint.coord;
      num1 = currentMapCoord.HasValue ? (currentMapCoord.GetValueOrDefault() == coord ? 1 : 0) : 0;
    }
    else
      num1 = 0;
    bool flag1 = num1 != 0;
    int num2;
    if (runState.Map.SecondBossMapPoint == null)
    {
      MapCoord? currentMapCoord = runState.CurrentMapCoord;
      MapCoord coord = runState.Map.BossMapPoint.coord;
      num2 = currentMapCoord.HasValue ? (currentMapCoord.GetValueOrDefault() == coord ? 1 : 0) : 0;
    }
    else
      num2 = 0;
    bool flag2 = num2 != 0;
    if (room.RoomType == RoomType.Boss && runState.CurrentActIndex == runState.Acts.Count - 1 && flag1 | flag2)
      RunManager.Instance.WinTime = RunManager.Instance.RunTime;
    room.MarkPreFinished();
    await SaveManager.Instance.SaveRun((AbstractRoom) room, false);
    NMapScreen.Instance?.SetTravelEnabled(true);
    SaveManager.Instance.UpdateProgressAfterCombatWon(localPlayer, room);
    AchievementsHelper.CheckForDefeatedAllEnemiesAchievement(runState.Act, localPlayer);
    SaveManager.Instance.SaveProgressFile();
    if (room.RoomType == RoomType.Boss)
      AchievementsHelper.AfterBossDefeated(localPlayer);
    combatState.MultiplayerScalingModel?.OnCombatFinished();
    if (this._state != null)
    {
      Action<CombatRoom> combatWon = this.CombatWon;
      if (combatWon != null)
        combatWon(room);
    }
    RunManager.Instance.ActionExecutor.Unpause();
    RunManager.Instance.ActionQueueSynchronizer.SetCombatState(ActionSynchronizerCombatState.NotInCombat);
    NRunMusicController.Instance?.UpdateTrack();
    if (this._state == null)
    {
      combatState = (CombatState) null;
      localPlayer = (Player) null;
      runState = (IRunState) null;
      room = (CombatRoom) null;
    }
    else
    {
      Action<CombatRoom> combatEnded = this.CombatEnded;
      if (combatEnded == null)
      {
        combatState = (CombatState) null;
        localPlayer = (Player) null;
        runState = (IRunState) null;
        room = (CombatRoom) null;
      }
      else
      {
        combatEnded(room);
        combatState = (CombatState) null;
        localPlayer = (Player) null;
        runState = (IRunState) null;
        room = (CombatRoom) null;
      }
    }
  }

  public void RemoveCreature(Creature creature)
  {
    if (creature.IsMonster)
    {
      creature.Monster.BeforeRemovedFromRoom();
      creature.Monster.ResetStateMachine();
    }
    this.StateTracker.Unsubscribe(creature);
    Action<CombatState> creaturesChanged = this.CreaturesChanged;
    if (creaturesChanged == null)
      return;
    creaturesChanged(this._state);
  }

  public async Task<bool> CheckWinCondition()
  {
    if (this._pendingLoss != (CombatManager.PendingLossState) null)
    {
      this.ProcessPendingLoss();
      return true;
    }
    if (!this.IsEnding)
      return false;
    await this.EndCombatInternal();
    return true;
  }

  private async Task ExecuteEnemyTurn(Func<Task>? actionDuringEnemyTurn = null)
  {
    if (!this.IsInProgress)
      return;
    this.CombatCt.ThrowIfCancellationRequested();
    if (actionDuringEnemyTurn != null)
      await actionDuringEnemyTurn();
    foreach (Creature creature in this._state.Enemies.ToList<Creature>())
    {
      Creature enemy = creature;
      if (this._state.ContainsCreature(enemy))
      {
        NCreature creatureNode = NCombatRoom.Instance?.GetCreatureNode(enemy);
        if (creatureNode != null)
          await creatureNode.PerformIntent();
        await enemy.TakeTurn();
        this.CombatCt.ThrowIfCancellationRequested();
        await this.WaitForUnpause();
        int num = await this.CheckWinCondition() ? 1 : 0;
        if (!this.IsInProgress)
          return;
        enemy = (Creature) null;
      }
    }
    RunManager.Instance.ChecksumTracker.GenerateChecksum("After enemy turn end", (GameAction) null);
    await this.EndEnemyTurn();
  }

  private async Task WaitForActionThenEndTurn(GameAction action, Func<Task>? actionDuringEnemyTurn)
  {
    await action.CompletionTask;
    await this.AfterAllPlayersReadyToEndTurn(actionDuringEnemyTurn);
  }

  private async Task AfterAllPlayersReadyToEndTurn(Func<Task>? actionDuringEnemyTurn = null)
  {
    if (!this.IsInProgress)
      return;
    this.CombatCt.ThrowIfCancellationRequested();
    this.EndingPlayerTurnPhaseOne = true;
    RunManager.Instance.ActionQueueSynchronizer.SetCombatState(ActionSynchronizerCombatState.EndTurnPhaseOne);
    await this.WaitUntilQueueIsEmptyOrWaitingOnNonPlayerDrivenAction();
    await this.EndPlayerTurnPhaseOneInternal();
    if (this.IsInProgress && RunManager.Instance.NetService.Type != NetGameType.Replay)
      RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue((GameAction) new ReadyToBeginEnemyTurnAction(LocalContext.GetMe((ICombatState) this._state), actionDuringEnemyTurn));
    this.EndingPlayerTurnPhaseOne = false;
  }

  private async Task WaitUntilQueueIsEmptyOrWaitingOnNonPlayerDrivenAction()
  {
    GameAction currentlyRunningAction = RunManager.Instance.ActionExecutor.CurrentlyRunningAction;
    if (currentlyRunningAction == null)
      ;
    else if (!ActionQueueSet.IsGameActionPlayerDriven(currentlyRunningAction))
      ;
    else
    {
      TaskCompletionSource completionSource = new TaskCompletionSource();
      RunManager.Instance.ActionExecutor.AfterActionExecuted += new Action<GameAction>(AfterActionExecuted);
      await completionSource.Task;
      RunManager.Instance.ActionExecutor.AfterActionExecuted -= new Action<GameAction>(AfterActionExecuted);

      void AfterActionExecuted(GameAction action)
      {
        GameAction readyAction = RunManager.Instance.ActionQueueSet.GetReadyAction();
        if (readyAction != null && ActionQueueSet.IsGameActionPlayerDriven(readyAction))
          return;
        completionSource.SetResult();
      }
    }
  }

  /// <summary>
  /// DO NOT CALL THIS unless you're in this class or ModelTest.
  /// This calls all end-of-turn hooks that could require player choices to be made.
  /// </summary>
  public async Task EndPlayerTurnPhaseOneInternal()
  {
    List<Player> playersEndingTurn;
    List<(Player, HookPlayerChoiceContext)> autoPostPlayContexts;
    List<HookPlayerChoiceContext> playerEndContexts;
    if (this._state == null)
    {
      playersEndingTurn = (List<Player>) null;
      autoPostPlayContexts = (List<(Player, HookPlayerChoiceContext)>) null;
      playerEndContexts = (List<HookPlayerChoiceContext>) null;
    }
    else
    {
      CombatState state1 = this._state;
      // ISSUE: explicit non-virtual call
      if ((state1 != null ? (__nonvirtual (state1.CurrentSide) != CombatSide.Player ? 1 : 0) : 1) != 0)
        throw new InvalidOperationException($"EndPlayerTurn called while the current side is {this._state?.CurrentSide}!");
      await this.WaitForUnpause();
      lock (this._playerReadyLock)
      {
        List<Player> playerList;
        if (this._playersTakingExtraTurn.Count <= 0)
        {
          CombatState state2 = this._state;
          // ISSUE: explicit non-virtual call
          playerList = (state2 != null ? __nonvirtual (state2.Players).ToList<Player>() : (List<Player>) null) ?? new List<Player>();
        }
        else
          playerList = this._playersTakingExtraTurn.ToList<Player>();
        playersEndingTurn = playerList;
      }
      autoPostPlayContexts = new List<(Player, HookPlayerChoiceContext)>();
      Player player;
      HookPlayerChoiceContext playerChoiceContext;
      foreach (Player player1 in playersEndingTurn)
      {
        player = player1;
        if (this._state != null)
        {
          ulong? netId = LocalContext.NetId;
          if (netId.HasValue)
          {
            player.PlayerCombatState.Phase = PlayerTurnPhase.AutoPostPlay;
            Player owner = player;
            netId = LocalContext.NetId;
            long localPlayerId = (long) netId.Value;
            playerChoiceContext = new HookPlayerChoiceContext(owner, (ulong) localPlayerId, GameActionType.CombatPlayPhaseOnly);
            int num = await playerChoiceContext.AssignTaskAndWaitForPauseOrCompletion(Hook.AfterAutoPostPlayPhaseEntered(playerChoiceContext, (ICombatState) this._state, player)) ? 1 : 0;
            autoPostPlayContexts.Add((player, playerChoiceContext));
            playerChoiceContext = (HookPlayerChoiceContext) null;
            player = (Player) null;
          }
        }
      }
      foreach ((Player, HookPlayerChoiceContext) valueTuple in autoPostPlayContexts)
      {
        player = valueTuple.Item1;
        await valueTuple.Item2.WaitForCompletion();
        player.PlayerCombatState.Phase = PlayerTurnPhase.End;
        player = (Player) null;
      }
      if (this._state != null)
        await Hook.BeforeTurnEnd((ICombatState) this._state, this._state.CurrentSide, playersEndingTurn.Select<Player, Creature>((Func<Player, Creature>) (p => p.Creature)));
      if (await this.CheckWinCondition())
      {
        playersEndingTurn = (List<Player>) null;
        autoPostPlayContexts = (List<(Player, HookPlayerChoiceContext)>) null;
        playerEndContexts = (List<HookPlayerChoiceContext>) null;
      }
      else
      {
        playerEndContexts = new List<HookPlayerChoiceContext>();
        foreach (Player player2 in playersEndingTurn)
        {
          if (LocalContext.NetId.HasValue)
          {
            playerChoiceContext = new HookPlayerChoiceContext(player2, LocalContext.NetId.Value, GameActionType.Combat);
            int num = await playerChoiceContext.AssignTaskAndWaitForPauseOrCompletion(this.DoTurnEnd(player2, (PlayerChoiceContext) playerChoiceContext)) ? 1 : 0;
            playerEndContexts.Add(playerChoiceContext);
            playerChoiceContext = (HookPlayerChoiceContext) null;
          }
        }
        foreach (HookPlayerChoiceContext playerChoiceContext1 in playerEndContexts)
          await playerChoiceContext1.WaitForCompletion();
        if (this._state != null)
        {
          foreach (Player player3 in playersEndingTurn)
            await Hook.BeforeFlush((ICombatState) this._state, player3);
        }
        RunManager.Instance.ChecksumTracker.GenerateChecksum("After player turn phase one end", (GameAction) null);
        int num1 = await this.CheckWinCondition() ? 1 : 0;
        playersEndingTurn = (List<Player>) null;
        autoPostPlayContexts = (List<(Player, HookPlayerChoiceContext)>) null;
        playerEndContexts = (List<HookPlayerChoiceContext>) null;
      }
    }
  }

  /// <summary>
  /// Executes turn end hooks for a player.
  /// If player choice occurs during this method, it uses the passed choice context. This way, each player's turn end
  /// runs independently of all others.
  /// </summary>
  private async Task DoTurnEnd(Player player, PlayerChoiceContext choiceContext)
  {
    await player.PlayerCombatState.OrbQueue.BeforeTurnEnd(choiceContext);
    List<CardModel> turnEndCards;
    if (this.IsOverOrEnding)
    {
      turnEndCards = (List<CardModel>) null;
    }
    else
    {
      CardPile pile = PileType.Hand.GetPile(player);
      PileType.Discard.GetPile(player);
      turnEndCards = new List<CardModel>();
      List<CardModel> cardModelList = new List<CardModel>();
      foreach (CardModel card in (IEnumerable<CardModel>) pile.Cards)
      {
        if (card.HasTurnEndInHandEffect)
          turnEndCards.Add(card);
        else if (card.Keywords.Contains(CardKeyword.Ethereal) && Hook.ShouldEtherealTrigger(player.Creature.CombatState, card))
          cardModelList.Add(card);
      }
      foreach (CardModel card in cardModelList)
        await CardCmd.Exhaust(choiceContext, card, true);
      foreach (CardModel cardModel in turnEndCards)
        await cardModel.OnTurnEndInHandWrapper(choiceContext);
      turnEndCards = (List<CardModel>) null;
    }
  }

  private async Task EndEnemyTurnInternal()
  {
    List<Creature> enemies = this._state.CreaturesOnCurrentSide.ToList<Creature>();
    await Hook.BeforeTurnEnd((ICombatState) this._state, this._state.CurrentSide, (IEnumerable<Creature>) enemies);
    foreach (Player player in (IEnumerable<Player>) this._state.Players)
      player.PlayerCombatState.EndOfTurnCleanup();
    await Hook.AfterTurnEnd((ICombatState) this._state, this._state.CurrentSide, (IEnumerable<Creature>) enemies);
    enemies = (List<Creature>) null;
  }

  private async Task AfterAllPlayersReadyToBeginEnemyTurn(Func<Task>? actionDuringEnemyTurn = null)
  {
    if (!this.IsInProgress)
      return;
    this.CombatCt.ThrowIfCancellationRequested();
    this.EndingPlayerTurnPhaseTwo = true;
    RunManager.Instance.ActionQueueSynchronizer.SetCombatState(ActionSynchronizerCombatState.NotPlayPhase);
    Action<CombatState> switchToEnemyTurn = this.AboutToSwitchToEnemyTurn;
    if (switchToEnemyTurn != null)
      switchToEnemyTurn(this._state);
    await Task.Yield();
    await this.EndPlayerTurnPhaseTwoInternal();
    await this.SwitchFromPlayerToEnemySide(actionDuringEnemyTurn);
    this.EndingPlayerTurnPhaseTwo = false;
  }

  /// <summary>
  /// DO NOT CALL THIS unless you're in this class or ModelTest.
  /// This does all the player state cleanup for the end of their turn. It must not call any hooks that might cause
  /// player choices to occur.
  /// </summary>
  public async Task EndPlayerTurnPhaseTwoInternal()
  {
    if (this._state.CurrentSide != CombatSide.Player)
      throw new InvalidOperationException($"EndPlayerTurnPhaseTwo called while the current side is {this._state.CurrentSide}!");
    List<Player> playersEndingTurn;
    lock (this._playerReadyLock)
      playersEndingTurn = this._playersTakingExtraTurn.Count > 0 ? this._playersTakingExtraTurn.ToList<Player>() : this._state.Players.ToList<Player>();
    List<HookPlayerChoiceContext> flushPlayerHandContexts = new List<HookPlayerChoiceContext>();
    foreach (Player player in playersEndingTurn)
    {
      if (this._state != null)
      {
        ulong? netId = LocalContext.NetId;
        if (netId.HasValue)
        {
          Player owner = player;
          netId = LocalContext.NetId;
          long localPlayerId = (long) netId.Value;
          HookPlayerChoiceContext playerChoiceContext = new HookPlayerChoiceContext(owner, (ulong) localPlayerId, GameActionType.CombatPlayPhaseOnly);
          int num = await playerChoiceContext.AssignTaskAndWaitForPauseOrCompletion(this.FlushPlayerHand(player, playerChoiceContext)) ? 1 : 0;
          flushPlayerHandContexts.Add(playerChoiceContext);
          playerChoiceContext = (HookPlayerChoiceContext) null;
        }
      }
    }
    foreach (HookPlayerChoiceContext playerChoiceContext in flushPlayerHandContexts)
      await playerChoiceContext.WaitForCompletion();
    if (this._state != null)
    {
      await Hook.AfterTurnEnd((ICombatState) this._state, this._state.CurrentSide, playersEndingTurn.Select<Player, Creature>((Func<Player, Creature>) (p => p.Creature)));
      this.CombatCt.ThrowIfCancellationRequested();
    }
    RunManager.Instance.ChecksumTracker.GenerateChecksum("after player turn phase two end", (GameAction) null);
    playersEndingTurn = (List<Player>) null;
    flushPlayerHandContexts = (List<HookPlayerChoiceContext>) null;
  }

  private async Task FlushPlayerHand(Player player, HookPlayerChoiceContext playerChoiceContext)
  {
    CombatState state;
    List<CardModel> cardsToFlush;
    List<CardModel> cardsToRetain;
    if (player.Creature.IsDead)
    {
      state = (CombatState) null;
      cardsToFlush = (List<CardModel>) null;
      cardsToRetain = (List<CardModel>) null;
    }
    else if (this._state == null || player.PlayerCombatState == null)
    {
      Log.Warn($"Combat state is null. Assuming that the run has been cleaned up. (CombatState: {this._state} PlayerCombatState: {player.PlayerCombatState})");
      state = (CombatState) null;
      cardsToFlush = (List<CardModel>) null;
      cardsToRetain = (List<CardModel>) null;
    }
    else
    {
      state = this._state;
      cardsToFlush = new List<CardModel>();
      cardsToRetain = new List<CardModel>();
      bool flag = Hook.ShouldFlush((ICombatState) state, player);
      foreach (CardModel card in (IEnumerable<CardModel>) PileType.Hand.GetPile(player).Cards)
      {
        if (!flag || card.ShouldRetainThisTurn)
          cardsToRetain.Add(card);
        else
          cardsToFlush.Add(card);
      }
      if (cardsToFlush.Count > 0)
      {
        IReadOnlyList<CardPileAddResult> cardPileAddResultList = await CardPileCmd.Add((IEnumerable<CardModel>) cardsToFlush, PileType.Discard);
        this.CombatCt.ThrowIfCancellationRequested();
      }
      await Hook.AfterFlush((ICombatState) state, player, (PlayerChoiceContext) playerChoiceContext, (IReadOnlyCollection<CardModel>) cardsToFlush, (IReadOnlyCollection<CardModel>) cardsToRetain);
      this.CombatCt.ThrowIfCancellationRequested();
      player.PlayerCombatState.EndOfTurnCleanup();
      state = (CombatState) null;
      cardsToFlush = (List<CardModel>) null;
      cardsToRetain = (List<CardModel>) null;
    }
  }

  /// <summary>
  /// DO NOT CALL THIS unless you're in this class or ModelTest.
  /// This switches from the player side to the enemy side, handling extra player turns if necessary.
  /// </summary>
  /// <param name="actionDuringEnemyTurn">Optional action to execute during the enemy turn. This is useful for tests.</param>
  public async Task SwitchFromPlayerToEnemySide(Func<Task>? actionDuringEnemyTurn = null)
  {
    if (this._state == null)
      return;
    List<Player> list;
    lock (this._playerReadyLock)
    {
      this._playersTakingExtraTurn.Clear();
      foreach (Player player in (IEnumerable<Player>) this._state.Players)
      {
        if (Hook.ShouldTakeExtraTurn((ICombatState) this._state, player))
        {
          Log.Info($"Player {player.NetId} ({player.Character.Id.Entry}) is taking an extra turn");
          this._playersTakingExtraTurn.Add(player);
        }
      }
      list = this._playersTakingExtraTurn.ToList<Player>();
    }
    this.SwitchSides();
    foreach (Player player in list)
    {
      if (this._state == null)
        return;
      await Hook.AfterTakingExtraTurn((ICombatState) this._state, player);
    }
    await this.WaitForUnpause();
    await this.StartTurn(actionDuringEnemyTurn);
  }

  private void SwitchSides()
  {
    if (this._state == null)
      return;
    bool flag;
    lock (this._playerReadyLock)
      flag = this._playersTakingExtraTurn.Count > 0;
    if (this._state.CurrentSide == CombatSide.Player && !flag)
    {
      this._state.CurrentSide = CombatSide.Enemy;
    }
    else
    {
      this._state.CurrentSide = CombatSide.Player;
      IReadOnlyList<Player> playerList;
      if (flag)
      {
        playerList = (IReadOnlyList<Player>) this._playersTakingExtraTurn;
      }
      else
      {
        playerList = this._state.Players;
        ++this._state.RoundNumber;
      }
      foreach (Player player in (IEnumerable<Player>) playerList)
        player.PlayerCombatState.IncrementTurnNumber();
    }
    foreach (Creature creature in (IEnumerable<Creature>) this._state.Creatures)
      creature.OnSideSwitch();
    Action<CombatState> turnEnded = this.TurnEnded;
    if (turnEnded == null)
      return;
    turnEnded(this._state);
  }

  /// <summary>Pause combat.</summary>
  public void Pause()
  {
    if (NonInteractiveMode.IsActive || !this.IsInProgress)
      return;
    this.IsPaused = true;
  }

  /// <summary>Un-pause combat.</summary>
  public void Unpause()
  {
    if (NonInteractiveMode.IsActive)
      return;
    this.IsPaused = false;
  }

  /// <summary>
  /// Returns true if the passed player is taking part in the current player turn.
  /// Returns false if some player is taking an extra turn, and it's not us.
  /// If it is not the player turn, then this returns false.
  /// </summary>
  public bool IsPartOfPlayerTurn(Player player)
  {
    CombatState state = this._state;
    // ISSUE: explicit non-virtual call
    if ((state != null ? (__nonvirtual (state.CurrentSide) != CombatSide.Player ? 1 : 0) : 1) != 0)
      return false;
    return this._playersTakingExtraTurn.Count == 0 || this._playersTakingExtraTurn.Contains(player);
  }

  public async Task WaitForUnpause()
  {
    if (NonInteractiveMode.IsActive)
      return;
    while (this.IsPaused && this.IsInProgress && this._state != null)
    {
      double num = (double) await NGame.Instance.AwaitProcessFrame();
    }
  }

  /// <summary>
  /// WARNING: ONLY CALL THIS IN TESTS!
  /// Force the specified card to be moved to the top of the next shuffle.
  /// Useful for tests for shuffle tests where the first card drawn afterwards matters.
  /// </summary>
  /// <param name="card">Card to force to the top.</param>
  public void DebugForceTopCardOnNextShuffle(CardModel card)
  {
    card.AssertMutable();
    this.DebugForcedTopCardOnNextShuffle = card;
  }

  /// <summary>
  /// WARNING: ONLY CALL THIS IN TESTS!
  /// Clear the forced specified card to be moved to the top of the next shuffle.
  /// Useful for tests for shuffle tests where the first card drawn afterwards matters.
  /// </summary>
  public void DebugClearForcedTopCardOnNextShuffle()
  {
    this.DebugForcedTopCardOnNextShuffle = (CardModel) null;
  }

  private sealed record PendingLossState(CombatState State, CombatRoom Room);
}
