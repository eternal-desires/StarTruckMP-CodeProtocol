using System;
using System.Collections.Generic;
using System.Linq;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Client.UI;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;
using UnityEngine;

namespace StarTruckMP.Client.Interaction;

/// <summary>What happens when another player asks to come aboard or to tow our truck.</summary>
public enum Answer { Ask, Always, Never }

/// <summary>
/// What players do with each other: visits, tows and shared items. Visits and tows need both to agree,
/// so this also keeps the questions that are open, and says what the action key does at the moment.
/// Main thread only.
/// </summary>
internal sealed class Interactions
{
    private const double QuestionTimeout = 40.0;  // seconds; the server forgets questions after 45
    private const double AskPause = 1.2;          // the server ignores questions that follow faster
    private const double LookInterval = 0.2;

    private readonly record struct Question(RequestKind Kind, int Player, double Time);

    private readonly NetworkEventsComponent _net;
    private readonly List<Question> _incoming = new();
    private readonly HashSet<int> _visitors = new();
    private Question? _asked;
    private int _hostId = -1;       // whose truck we visit, as the server knows it
    private double _nextLook, _nextAsk;
    private Action _action;

    internal Boarding Boarding { get; }
    internal Towing Towing { get; }
    internal SharedItems Items { get; }

    internal Interactions(NetworkEventsComponent net)
    {
        _net = net;
        Boarding = new Boarding(this);
        Towing = new Towing(this, net);
        Items = new SharedItems(this);
    }

    internal bool HasVisitors => _visitors.Count > 0;
    internal bool IsVisitor(int netId) => _visitors.Contains(netId);

    /// <summary>What the action key does right now, or null.</summary>
    internal string Hint { get; private set; }

    /// <summary>The question that is waiting for our answer, or null.</summary>
    internal string Prompt
    {
        get
        {
            if (_incoming.Count == 0) return null;
            var question = _incoming[0];
            return question.Kind == RequestKind.Board
                ? $"{NameOf(question.Player)} wants to come aboard your truck."
                : $"{NameOf(question.Player)} wants to take your truck in tow.";
        }
    }

    /// <summary>From the moment the warp gate takes over until we are out in the next sector.</summary>
    private static bool IsWarping => WarpDrive.Instance != null && !WarpDrive.Instance.IsInactive;

    internal void Tick()
    {
        if (IsWarping) EndForWarp();
        Boarding.Tick();
        Towing.Tick();
        Items.Tick();

        _incoming.RemoveAll(q => FrameClock.Now - q.Time > QuestionTimeout || _net.Find(q.Player) == null);
        if (_asked is { } asked && FrameClock.Now - asked.Time > QuestionTimeout)
        {
            _asked = null;
            Notify($"{NameOf(asked.Player)} didn't answer.");
        }

        if (FrameClock.Now >= _nextLook)
        {
            _nextLook = FrameClock.Now + LookInterval;
            FindAction();
        }

        var menu = MultiplayerMenuComponent.Instance;
        if (menu != null && menu.IsUsingKeyboard) return;
        if (_incoming.Count > 0)
        {
            if (Input.GetKeyDown(App.AcceptKey.Value)) AnswerFirst(true);
            else if (Input.GetKeyDown(App.DeclineKey.Value)) AnswerFirst(false);
        }
        if (_action != null && Input.GetKeyDown(App.ActionKey.Value)) RunAction();
    }

    #region Action key

    /// <summary>There is one key for everything; what it does depends on where we are.</summary>
    private void FindAction()
    {
        _action = null;
        Hint = null;
        if (!Network.IsConnected || PlayerState.Truck == null || PlayerLocation.instance == null || IsWarping) return;

        if (Towing.IsActive)
            SetAction(Towing.IsPulling ? $"let go of {TruckOf(Towing.PartnerId)}" : $"cut loose from {TruckOf(Towing.PartnerId)}", EndTow);
        else if (Boarding.IsAtAirlock)
            SetAction($"leave {TruckOf(Boarding.HostId)}", Boarding.Leave);
        else if (_asked is { } asked)
            SetAction($"stop asking {NameOf(asked.Player)}", CancelQuestion);
        else if (Boarding.IsAboard)
        {
            // Anywhere else in there: a visitor is never stuck and never has to ask.
            if (!Boarding.IsInAirlock) SetAction("go back to your own truck", EndVisit);
        }
        else if (!Boarding.IsPlayerInTruck)
        {
            var host = _net.Players.Where(p => p.CanInteract).OrderBy(Boarding.DistanceToHatch).FirstOrDefault();
            if (host != null && Boarding.CanBoard(host))
                SetAction($"ask {NameOf(host.NetId)} to let you in", () => Ask(RequestKind.Board, host.NetId));
        }
        else if (Towing.FindCandidate() is { } other)
            SetAction($"take {TruckOf(other.NetId)} in tow", () => Ask(RequestKind.Tow, other.NetId));
    }

    private void SetAction(string what, Action action)
    {
        Hint = $"[{App.ActionKey.Value}]  {what}";
        _action = action;
    }

    internal void RunAction()
    {
        var action = _action;
        _action = null;
        _nextLook = 0;
        action?.Invoke();
    }

    #endregion

    #region Questions

    private void Ask(RequestKind kind, int target)
    {
        if (FrameClock.Now < _nextAsk) return;
        _nextAsk = FrameClock.Now + AskPause;
        _asked = new Question(kind, target, FrameClock.Now);
        Send(kind, RequestAction.Ask, target);
        Notify(kind == RequestKind.Board ? $"Asked {NameOf(target)} to let you in..." : $"Asked {NameOf(target)} whether you may tow them...");
    }

    private void CancelQuestion()
    {
        if (_asked is not { } asked) return;
        _asked = null;
        Send(asked.Kind, RequestAction.End, asked.Player);
    }

    internal void AnswerFirst(bool accept)
    {
        if (_incoming.Count == 0) return;
        var question = _incoming[0];
        _incoming.RemoveAt(0);
        Reply(question.Kind, question.Player, accept);
    }

    private void Reply(RequestKind kind, int player, bool accept)
    {
        // Towing starts on our side first: if that isn't possible the other side never hears of it.
        if (accept && kind == RequestKind.Tow && !Towing.Start(player, Network.NetId))
        {
            Notify("That isn't possible right now: both trucks have to be undocked and without trailers.");
            accept = false;
        }
        Send(kind, accept ? RequestAction.Accept : RequestAction.Decline, player);
        if (!accept) return;
        if (kind == RequestKind.Board) _visitors.Add(player);
        Notify(kind == RequestKind.Board ? $"{NameOf(player)} is coming aboard." : $"{NameOf(player)} is towing you.");
    }

    private static void Send(RequestKind kind, RequestAction action, int target) =>
        Network.SendServerMessage(new PlayerRequestCmd { Kind = kind, Action = action, Target = target }, PacketType.PlayerRequest);

    internal void Handle(PlayerRequestDto dto)
    {
        switch (dto.Action)
        {
            case RequestAction.Ask: Asked(dto.Kind, dto.From); break;
            case RequestAction.Accept: Accepted(dto.Kind, dto.From); break;
            case RequestAction.Decline:
                if (_asked is not { } asked || asked.Kind != dto.Kind || asked.Player != dto.From) return;
                _asked = null;
                Notify(dto.Kind == RequestKind.Board ? $"{NameOf(dto.From)} doesn't want visitors now." : $"{NameOf(dto.From)} doesn't want to be towed now.");
                break;
            case RequestAction.End: Ended(dto.Kind, dto.From); break;
        }
        _nextLook = 0;
    }

    private void Asked(RequestKind kind, int player)
    {
        _incoming.RemoveAll(q => q.Kind == kind && q.Player == player);
        var answer = kind == RequestKind.Board ? App.Visitors.Value : App.TowRequests.Value;
        if (answer == Answer.Ask) _incoming.Add(new Question(kind, player, FrameClock.Now));
        else Reply(kind, player, answer == Answer.Always);
    }

    private void Accepted(RequestKind kind, int player)
    {
        var expected = _asked is { } asked && asked.Kind == kind && asked.Player == player;
        _asked = null;
        var other = _net.Find(player);
        if (kind == RequestKind.Board)
        {
            if (expected && other != null && Boarding.Enter(other))
            {
                _hostId = player;
                return;
            }
            if (expected) Notify("You are too far from their hatch now. Get closer and ask again.");
        }
        else
        {
            if (expected && Towing.Start(Network.NetId, player))
            {
                Notify($"{NameOf(player)} is on your maglock. Drive gently!");
                return;
            }
            if (expected) Notify("Their truck can't be towed right now.");
        }
        Send(kind, RequestAction.End, player);
    }

    private void Ended(RequestKind kind, int player)
    {
        _incoming.RemoveAll(q => q.Kind == kind && q.Player == player);
        if (_asked is { } asked && asked.Kind == kind && asked.Player == player) _asked = null;

        if (kind == RequestKind.Tow)
        {
            if (Towing.PartnerId != player) return;
            Towing.Stop();
            Notify($"The tow with {NameOf(player)} is over.");
            return;
        }
        if (_hostId == player)
        {
            _hostId = -1;
            if (!Boarding.IsAboard) return;
            Boarding.SendHome();
            Notify($"The visit is over, you are back in your own truck.");
        }
        else RemoveVisitor(player);
    }

    #endregion

    #region Ending things

    /// <summary>Our visit is over, wherever we are right now.</summary>
    internal void EndVisit()
    {
        Boarding.SendHome();
        VisitLeft();
    }

    /// <summary>We are out of the other truck.</summary>
    internal void VisitLeft()
    {
        if (_hostId == -1) return;
        Send(RequestKind.Board, RequestAction.End, _hostId);
        _hostId = -1;
    }

    internal void SendBack(int visitor)
    {
        if (!_visitors.Contains(visitor)) return;
        Send(RequestKind.Board, RequestAction.End, visitor);
        RemoveVisitor(visitor);
    }

    private void RemoveVisitor(int player)
    {
        if (!_visitors.Remove(player)) return;
        Notify($"{NameOf(player)} left your truck.");
        if (!HasVisitors) Items.WithdrawTruck();
    }

    internal void EndTow()
    {
        var partner = Towing.PartnerId;
        if (partner == -1) return;
        Towing.Stop();
        Send(RequestKind.Tow, RequestAction.End, partner);
        Notify($"The tow with {NameOf(partner)} is over.");
    }

    /// <summary>Nobody can come along through a warp gate, so everyone is let go before it starts.</summary>
    private void EndForWarp()
    {
        EndTow();
        if (Boarding.IsAboard) EndVisit();
        foreach (var visitor in _visitors.ToArray()) SendBack(visitor);
    }

    /// <summary>Another sector or no server: nothing we did with others goes on there.</summary>
    internal void Reset()
    {
        if (Boarding.IsAboard) Boarding.SendHome();
        Towing.Reset();
        Items.Reset();
        _incoming.Clear();
        _visitors.Clear();
        _asked = null;
        _hostId = -1;
        _action = null;
        Hint = null;
    }

    /// <summary>A player left the server or our sector.</summary>
    internal void Forget(int netId)
    {
        _incoming.RemoveAll(q => q.Player == netId);
        if (_asked is { } asked && asked.Player == netId) _asked = null;
        Towing.Forget(netId);
        if (_hostId == netId)
        {
            _hostId = -1;
            Boarding.SendHome();
        }
        RemoveVisitor(netId);
    }

    #endregion

    internal string NameOf(int netId)
    {
        var name = _net.Find(netId)?.Name;
        return string.IsNullOrWhiteSpace(name) ? $"Trucker {netId}" : name;
    }

    private string TruckOf(int netId)
    {
        var name = NameOf(netId);
        return name.EndsWith('s') ? $"{name}' truck" : $"{name}'s truck";
    }

    internal void Notify(string text) => MultiplayerMenuComponent.Instance?.AddNotice(text);
}