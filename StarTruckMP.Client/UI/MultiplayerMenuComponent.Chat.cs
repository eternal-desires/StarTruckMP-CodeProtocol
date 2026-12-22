using System.Collections.Concurrent;
using System.Collections.Generic;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;
using UnityEngine;

namespace StarTruckMP.Client.UI;

/// <summary>
/// Text chat: T (ChatKey) opens a line at the bottom left, Enter sends, Esc cancels.
/// Recent messages stay on screen for a few seconds; the last ones are shown while typing.
/// The server echoes every message back, so our own lines appear in the same order for everyone.
/// </summary>
public partial class MultiplayerMenuComponent
{
    private const int MaxChatLength = 200;
    private const int ChatHistory = 60;
    private const float ChatVisibleSeconds = 12f;
    private const float ChatFadeSeconds = 2f;
    private const float ChatWidth = 560f;
    private const string ChatControl = "StarTruckMP_ChatInput";

    private sealed class ChatLine
    {
        public string Rich;
        public double Time;
    }

    private readonly ConcurrentQueue<ChatDto> _chatIncoming = new();
    private readonly List<ChatLine> _chat = new();
    private bool _chatOpen;
    private string _chatText = "";
    private int _chatOpenedFrame = -10;
    private bool _chatFocusPending;
    private GUIStyle _chatLine, _chatBox;
    private Texture2D _chatTex;

    private void UpdateChat()
    {
        while (_chatIncoming.TryDequeue(out var dto)) AddChatLine(dto);

        if (_chatOpen && MultiplayerSession.State != SessionState.Connected)
            SetChatOpen(false);

        if (!_chatOpen && !_open && Input.GetKeyDown(App.ChatKey.Value) &&
            GameEventsComponent.InWorld && MultiplayerSession.State == SessionState.Connected)
            SetChatOpen(true);
    }

    private void AddChatLine(ChatDto dto)
    {
        var text = Escape(dto.Text);
        var rich = dto.System
            ? $"<i><color=#9AA3AD>{text}</color></i>"
            : $"<b><color={(dto.NetId == Network.NetId ? "#7FD1FF" : "#F5A623")}>{Escape(dto.Name)}</color></b>  {text}";
        _chat.Add(new ChatLine { Rich = rich, Time = FrameClock.Now });
        if (_chat.Count > ChatHistory) _chat.RemoveRange(0, _chat.Count - ChatHistory);
        App.Log.LogInfo(dto.System ? $"[Chat] {dto.Text}" : $"[Chat] {dto.Name}: {dto.Text}");
    }

    /// <summary>Tells the player something, in the chat and only on their screen.</summary>
    internal void AddNotice(string text) => AddChatLine(new ChatDto { System = true, Text = text });

    /// <summary>Players can't style their messages: a zero-width space breaks every rich text tag.</summary>
    private static string Escape(string text) => (text ?? "").Replace("<", "<\u200B");

    private void SetChatOpen(bool open)
    {
        if (open == _chatOpen) return;
        _chatOpen = open;
        _chatText = "";
        if (open)
        {
            _chatOpenedFrame = Time.frameCount;
            _chatFocusPending = true;
        }
        else
        {
            GUIUtility.keyboardControl = 0;
        }
        BlockGameInput(_open || _chatOpen);
    }

    private void SendChat()
    {
        var text = (_chatText ?? "").Trim();
        if (text.Length > MaxChatLength) text = text[..MaxChatLength];
        if (text.Length > 0 && Network.IsConnected)
            Network.SendServerMessage(new ChatCmd { Text = text }, PacketType.Chat);
        SetChatOpen(false);
    }

    private void DrawChat(float virtualWidth, float virtualHeight)
    {
        EnsureChatStyles();

        if (_chatOpen)
        {
            var e = Event.current;
            if (e.type == EventType.KeyDown)
            {
                // The key that opened the chat must not end up in the text field.
                if (Time.frameCount <= _chatOpenedFrame + 1 && !e.isMouse &&
                    (e.keyCode == App.ChatKey.Value || char.ToLowerInvariant(e.character) == char.ToLowerInvariant((char)App.ChatKey.Value)))
                {
                    e.Use();
                }
                else if (e.keyCode is KeyCode.Return or KeyCode.KeypadEnter || e.character == '\n')
                {
                    e.Use();
                    SendChat();
                    return;
                }
                else if (e.keyCode == KeyCode.Escape)
                {
                    e.Use();
                    SetChatOpen(false);
                    return;
                }
            }
        }

        var inputHeight = 34f;
        var bottom = virtualHeight - Mathf.Max(170f, virtualHeight * 0.2f);
        var x = 24f;
        var width = Mathf.Min(ChatWidth, virtualWidth - 48f);

        // Messages, newest at the bottom.
        var now = FrameClock.Now;
        var y = _chatOpen ? bottom - inputHeight - 6f : bottom;
        var maxLines = _chatOpen ? 12 : 6;
        var shown = 0;
        var oldColor = GUI.color;
        for (var i = _chat.Count - 1; i >= 0 && shown < maxLines; i--, shown++)
        {
            var line = _chat[i];
            var age = (float)(now - line.Time);
            var alpha = _chatOpen ? 1f : Mathf.Clamp01((ChatVisibleSeconds - age) / ChatFadeSeconds);
            if (alpha <= 0f) break;

            var content = new GUIContent(line.Rich);
            var height = _chatLine.CalcHeight(content, width - 16f) + 4f;
            y -= height;
            GUI.color = new Color(1f, 1f, 1f, alpha);
            GUI.Box(new Rect(x, y, width, height), GUIContent.none, _chatBox);
            GUI.Label(new Rect(x + 8f, y + 2f, width - 16f, height), content, _chatLine);
        }
        GUI.color = oldColor;

        if (!_chatOpen) return;

        GUI.SetNextControlName(ChatControl);
        _chatText = GUI.TextField(new Rect(x, bottom - inputHeight, width, inputHeight), _chatText ?? "", MaxChatLength, _field);
        if (_chatFocusPending)
        {
            GUI.FocusControl(ChatControl);
            _chatFocusPending = false;
        }
        var hint = $"Enter to send · Esc to cancel · {MaxChatLength - (_chatText?.Length ?? 0)} left";
        GUI.Label(new Rect(x, bottom + 2f, width, 22f), hint, _small);
    }

    private void EnsureChatStyles()
    {
        if (_chatLine != null && _chatTex != null) return;
        _chatTex = MakeTex(new Color(0.05f, 0.06f, 0.08f, 0.62f));
        _chatBox = new GUIStyle(GUI.skin.box);
        _chatBox.normal.background = _chatTex;
        _chatLine = new GUIStyle(GUI.skin.label) { fontSize = 17, wordWrap = true, richText = true };
        _chatLine.normal.textColor = new Color(0.95f, 0.95f, 0.96f);
    }
}
