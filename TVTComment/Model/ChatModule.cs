using ObservableUtils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.Linq;
using System.Reactive.Disposables;

namespace TVTComment.Model
{
    class ChatModRuleEntry
    {
        public ChatModRules.IChatModRule ChatModRule { get; set; }
        public int AppliedCount { get; set; }
        /// <summary>
        /// 最後に適用した日時(ローカル時刻)
        /// </summary>
        public DateTime? LastAppliedTime { get; set; }
    }

    class ChatModule : IDisposable
    {
        private readonly TVTCommentSettings settings;
        private readonly IPCModule ipc;
        private readonly ChatCollectServiceModule collectServiceModule;
        private readonly IEnumerable<ChatService.IChatService> chatServices;
        private readonly CompositeDisposable disposables = new CompositeDisposable();

        public ObservableValue<int> ChatPreserveCount { get; } = new ObservableValue<int>();
        public ObservableValue<bool> ClearChatsOnChannelChange { get; } = new ObservableValue<bool>();
        public ObservableValue<bool> NgCommentNotShow { get; } = new ObservableValue<bool>();
        public ObservableValue<bool> AddChannelLogOnChannelChange { get; } = new ObservableValue<bool>();
        public ObservableValue<bool> CommentLogSameUserHighlight { get; } = new ObservableValue<bool>();
        public ObservableValue<bool> UiFlashingDeterrence { get; } = new ObservableValue<bool>();
        public ObservableValue<bool> NXJikkyoImportDisable { get; } = new ObservableValue<bool>();

        private readonly ObservableCollection<Chat> chats = new ObservableCollection<Chat>();
        public ReadOnlyObservableCollection<Chat> Chats { get; }

        private readonly ObservableCollection<ChatModRuleEntry> chatModRules = new ObservableCollection<ChatModRuleEntry>();
        public ReadOnlyObservableCollection<ChatModRuleEntry> ChatModRules { get; }

        private const string ReplaceRegexExpressionDelimiter = "@@@@@";
        private bool viewerSupportsAsciiArt;

        public ChatModule(
            TVTCommentSettings settings, IEnumerable<ChatService.IChatService> chatServices,
            ChatCollectServiceModule collectServiceModule, IPCModule ipc, ChannelInformationModule channelInformationModule
        )
        {
            Chats = new ReadOnlyObservableCollection<Chat>(chats);
            ChatModRules = new ReadOnlyObservableCollection<ChatModRuleEntry>(chatModRules);

            this.settings = settings;
            this.chatServices = chatServices;
            this.ipc = ipc;
            this.collectServiceModule = collectServiceModule;
            disposables.Add(ChatPreserveCount.Subscribe(x => OnChatPreserveCountChanged()));
            disposables.Add(channelInformationModule.CurrentChannel.Subscribe(x =>
            {
                if (ClearChatsOnChannelChange.Value)
                    ClearChats();
                if (x != null && AddChannelLogOnChannelChange.Value)
                {
                    var msg = " ★" + x.ChannelName + " (" + x.ServiceName + ") ";
                    var chat = new Chat(DateTime.Now, msg, Chat.PositionType.Normal, Chat.SizeType.Normal, Color.White, "TvTComment system message", 0, true);
                    chat.SetSystemMsg(true);
                    while (ChatPreserveCount.Value > 0 && chats.Count >= ChatPreserveCount.Value)
                        chats.RemoveAt(0);
                    chats.Add(chat);
                }
            }));
            collectServiceModule.NewChatProduced += CollectServiceModule_NewChatProduced;
            ipc.MessageReceived += Ipc_MessageReceived;

            LoadSettings();
        }

        public void AddChatModRule(ChatModRules.IChatModRule modRule)
        {
            chatModRules.Add(new ChatModRuleEntry { ChatModRule = modRule, AppliedCount = 0 });
        }

        public void RemoveChatModRule(ChatModRules.IChatModRule modRule)
        {
            chatModRules.Remove(chatModRules.First(x => x.ChatModRule == modRule));
        }

        public void ClearChats()
        {
            chats.Clear();
        }

        public void SetHoverdUser(string target)
        {
            if (CommentLogSameUserHighlight.Value)
            {
                chats.ToList().ForEach(c => c.SetHoverdUser(target));
            }
        }

        private async void CollectServiceModule_NewChatProduced(IEnumerable<Chat> newChats)
        {
            foreach (Chat chat in newChats)
            {
                ApplyChatModRule(chat);
                if (NXJikkyoImportDisable.Value && chat.UserId?.StartsWith("nicolive:", StringComparison.Ordinal) == true)
                {
                    continue;
                }

                if (ChatPreserveCount.Value > 0 && (!chat.Ng || !NgCommentNotShow.Value))
                {
                    while (chats.Count >= ChatPreserveCount.Value)
                        chats.RemoveAt(0);
                }

                if (!chat.Ng || !NgCommentNotShow.Value)
                {
                    chats.Add(chat);
                }                

                if (!chat.Ng)
                {
                    IPC.IPCMessage.ChatIPCMessage msg = new IPC.IPCMessage.ChatIPCMessage { Chat = chat };
                    if (viewerSupportsAsciiArt && chat.SourceService?.Owner is ChatService.NichanChatService
                        && chat.Text.Contains('\n'))
                        msg.AsciiArt = chat.Text.Split('\n').Count(IsAsciiArtLine) >= 2;
                    await ipc.Send(msg);//スローされる可能性
                }
            }
        }

        private void Ipc_MessageReceived(IPC.IPCMessage.IIPCMessage message)
        {
            if (message is IPC.IPCMessage.CommandIPCMessage { CommandId: "SupportsAsciiArt" })
                viewerSupportsAsciiArt = true;
        }

        private static bool IsAsciiArtLine(string line)
        {
            const string outlineCharacters = @"/\|_()[]{}+-^／＼｜＿￣（）∧∨";
            if (!line.Any(c => outlineCharacters.Contains(c) || c is >= '\u2500' and <= '\u259f'))
                return false;

            int symbolCount = line.Count(c => char.IsPunctuation(c) || char.IsSymbol(c));
            int nonWhitespaceCount = line.Count(c => !char.IsWhiteSpace(c));
            return symbolCount * 2 >= nonWhitespaceCount;
        }

        public void Dispose()
        {
            collectServiceModule.NewChatProduced -= CollectServiceModule_NewChatProduced;
            ipc.MessageReceived -= Ipc_MessageReceived;
            SaveSettings();
            disposables.Dispose();
        }

        private void ApplyChatModRule(Chat chat)
        {
            foreach (ChatModRuleEntry modRule in ChatModRules)
            {
                if ((modRule.ChatModRule.TargetChatCollectServiceEntries == null || modRule.ChatModRule.TargetChatCollectServiceEntries.Contains(chat.SourceService))
                    && modRule.ChatModRule.Modify(chat))
                {
                    modRule.AppliedCount++;
                    modRule.LastAppliedTime = DateTime.Now;
                }
            }
        }

        private void OnChatPreserveCountChanged()
        {
            if (ChatPreserveCount.Value > 0)
            {
                while (chats.Count > ChatPreserveCount.Value)
                    chats.RemoveAt(0);
            }
        }

        private void LoadSettings()
        {
            ChatPreserveCount.Value = settings.ChatPreserveCount;
            ClearChatsOnChannelChange.Value = settings.ClearChatsOnChannelChange;
            NgCommentNotShow.Value = settings.NgCommentNotShow;
            AddChannelLogOnChannelChange.Value = settings.AddChannelLogOnChannelChange;
            CommentLogSameUserHighlight.Value = settings.CommentLogSameUserHighlight;
            NXJikkyoImportDisable.Value = settings.NXJikkyoImportDisable;
            UiFlashingDeterrence.Value = settings.UiFlashingDeterrence;
            var chatCollectServiceEntries = chatServices.SelectMany(x => x.ChatCollectServiceEntries).ToArray();
            var entities = settings.ChatModRules;
            foreach (var entity in entities)
            {
                var entry = new ChatModRuleEntry { AppliedCount = entity.AppliedCount, LastAppliedTime = entity.LastAppliedTime };
                var targetServices = entity.TargetChatCollectServiceEntries.Select(
                    entryName => chatCollectServiceEntries.SingleOrDefault(x => x.Id == entryName)
                ).Where(x => x != null);
                switch (entity.Type)
                {
                    case "WordNg":
                        entry.ChatModRule = new ChatModRules.WordNgChatModRule(targetServices, entity.Expression);
                        break;
                    case "UserNg":
                        entry.ChatModRule = new ChatModRules.UserNgChatModRule(targetServices, entity.Expression);
                        break;
                    case "IroKomeNg":
                        entry.ChatModRule = new ChatModRules.IroKomeNgChatModRule(targetServices);
                        break;
                    case "JyougeKomeNg":
                        entry.ChatModRule = new ChatModRules.JyougeKomeNgChatModRule(targetServices);
                        break;
                    case "JyougeIroKomeNg":
                        entry.ChatModRule = new ChatModRules.JyougeIroKomeNgChatModRule(targetServices);
                        break;
                    case "TextLengthNg":
                        if (!int.TryParse(entity.Expression, out int textLength))
                            textLength = 20;
                        entry.ChatModRule = new ChatModRules.TextLengthNg(targetServices, textLength);
                        break;
                    case "RandomizeColor":
                        entry.ChatModRule = new ChatModRules.RandomizeColorChatModRule(targetServices);
                        break;
                    case "SmallOnMultiLine":
                        int lineCount;
                        if (!int.TryParse(entity.Expression, out lineCount))
                            lineCount = 2;
                        entry.ChatModRule = new ChatModRules.SmallOnMultiLineChatModRule(targetServices, lineCount);
                        break;
                    case "RemoveAnchor":
                        entry.ChatModRule = new ChatModRules.RemoveAnchorChatModRule(targetServices);
                        break;
                    case "RemoveUrl":
                        entry.ChatModRule = new ChatModRules.RemoveUrlChatModRule(targetServices);
                        break;
                    case "RenderEmotionAsComment":
                        entry.ChatModRule = new ChatModRules.RenderEmotionAsCommentChatModRule(targetServices);
                        break;
                    case "RenderInfoAsComment":
                        entry.ChatModRule = new ChatModRules.RenderInfoAsCommentChatModRule(targetServices);
                        break;
                    case "SetColor":
                        string[] splited = entity.Expression.Split(',');
                        byte[] components = splited.Length == 4
                                            ? splited.Select(x => byte.TryParse(x, out byte num) ? num : (byte)255).ToArray()
                                            : new byte[] { 255, 255, 255, 255 };
                        entry.ChatModRule = new ChatModRules.SetColorChatModRule(
                            targetServices, Color.FromArgb(components[0], components[1], components[2], components[3])
                        );
                        break;
                    case "RemoveHashtag":
                        entry.ChatModRule = new ChatModRules.RemoveHashtagChatModRule(targetServices);
                        break;
                    case "RemoveMention":
                        entry.ChatModRule = new ChatModRules.RemoveMentionChatModRule(targetServices);
                        break;
                    case "RenderNicoadAsComment":
                        entry.ChatModRule = new ChatModRules.RenderNicoadAsCommentChatModRule(targetServices);
                        break;
                    case "ReplaceRegex":
                        var components2 = entity.Expression.Split(ReplaceRegexExpressionDelimiter, 2);
                        entry.ChatModRule = new ChatModRules.ReplaceRegexChatModRule(targetServices, components2[0], components2[1]);
                        break;
                    case "RegexNg":
                        entry.ChatModRule = new ChatModRules.RegexNgChatModRule(targetServices, entity.Expression);
                        break;
                    case "UrlNg":
                        entry.ChatModRule = new ChatModRules.UrlNgChatModRule(targetServices);
                        break;
                    case "MentionNg":
                        entry.ChatModRule = new ChatModRules.MentionNgChatModRule(targetServices);
                        break;
                    case "AnchorNg":
                        entry.ChatModRule = new ChatModRules.AnchorNgChatModRule(targetServices);
                        break;
                    default:
                        continue;
                }
                chatModRules.Add(entry);
            }
        }

        internal void SaveSettings()
        {
            settings.ChatPreserveCount = ChatPreserveCount.Value;
            settings.ClearChatsOnChannelChange = ClearChatsOnChannelChange.Value;
            settings.NgCommentNotShow = NgCommentNotShow.Value;
            settings.AddChannelLogOnChannelChange = AddChannelLogOnChannelChange.Value;
            settings.CommentLogSameUserHighlight = CommentLogSameUserHighlight.Value;
            settings.NXJikkyoImportDisable = NXJikkyoImportDisable.Value;
            settings.UiFlashingDeterrence = UiFlashingDeterrence.Value;
            settings.ChatModRules = chatModRules.Select(x =>
            {
                var entity = new Serialization.ChatModRuleEntity
                {
                    TargetChatCollectServiceEntries = x.ChatModRule.TargetChatCollectServiceEntries.Select(entry => entry.Id).ToArray(),
                    AppliedCount = x.AppliedCount,
                    LastAppliedTime = x.LastAppliedTime
                };

                switch (x.ChatModRule)
                {
                    case ChatModRules.WordNgChatModRule wordNg:
                        entity.Type = "WordNg";
                        entity.Expression = wordNg.Word;
                        break;
                    case ChatModRules.UserNgChatModRule userNg:
                        entity.Type = "UserNg";
                        entity.Expression = userNg.UserId;
                        break;
                    case ChatModRules.IroKomeNgChatModRule _:
                        entity.Type = "IroKomeNg";
                        break;
                    case ChatModRules.JyougeKomeNgChatModRule _:
                        entity.Type = "JyougeKomeNg";
                        break;
                    case ChatModRules.JyougeIroKomeNgChatModRule _:
                        entity.Type = "JyougeIroKomeNg";
                        break;
                    case ChatModRules.TextLengthNg textLength:
                        entity.Type = "TextLengthNg";
                        entity.Expression = textLength.MaxLength.ToString();
                        break;
                    case ChatModRules.RandomizeColorChatModRule _:
                        entity.Type = "RandomizeColor";
                        break;
                    case ChatModRules.SmallOnMultiLineChatModRule smallOnMultiLine:
                        entity.Type = "SmallOnMultiLine";
                        entity.Expression = smallOnMultiLine.LineCount.ToString();
                        break;
                    case ChatModRules.RemoveAnchorChatModRule _:
                        entity.Type = "RemoveAnchor";
                        break;
                    case ChatModRules.RemoveUrlChatModRule _:
                        entity.Type = "RemoveUrl";
                        break;
                    case ChatModRules.RenderEmotionAsCommentChatModRule _:
                        entity.Type = "RenderEmotionAsComment";
                        break;
                    case ChatModRules.RenderInfoAsCommentChatModRule _:
                        entity.Type = "RenderInfoAsComment";
                        break;
                    case ChatModRules.RemoveHashtagChatModRule _:
                        entity.Type = "RemoveHashtag";
                        break;
                    case ChatModRules.RemoveMentionChatModRule _:
                        entity.Type = "RemoveMention";
                        break;
                    case ChatModRules.SetColorChatModRule setColor:
                        entity.Type = "SetColor";
                        Color color = setColor.Color;
                        entity.Expression = $"{color.A},{color.R},{color.G},{color.B}";
                        break;
                    case ChatModRules.RenderNicoadAsCommentChatModRule _:
                        entity.Type = "RenderNicoadAsComment";
                        break;
                    case ChatModRules.ReplaceRegexChatModRule replaceRegex:
                        entity.Type = "ReplaceRegex";
                        entity.Expression = $"{replaceRegex.Regex}{ReplaceRegexExpressionDelimiter}{replaceRegex.Replacement}";
                        break;
                    case ChatModRules.RegexNgChatModRule regexNg:
                        entity.Type = "RegexNg";
                        entity.Expression = regexNg.Regex;
                        break;
                    case ChatModRules.UrlNgChatModRule _:
                        entity.Type = "UrlNg";
                        break;
                    case ChatModRules.MentionNgChatModRule _:
                        entity.Type = "MentionNg";
                        break;
                    case ChatModRules.AnchorNgChatModRule _:
                        entity.Type = "AnchorNg";
                        break;
                    default:
                        throw new Exception();
                }
                return entity;
            }).ToArray();
        }
    }
}
