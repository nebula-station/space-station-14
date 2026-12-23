using Robust.Client.UserInterface.RichText; // Trauma
using System.Numerics;
using System.Text; // Nebula - Monolith
using Content.Shared.CCVar;
using Content.Shared.Chat;
using Content.Shared.Speech;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client.Chat.UI
{
    public abstract partial class SpeechBubble : Control
    {
        [Dependency] private IGameTiming _timing = default!;
        [Dependency] private IEyeManager _eyeManager = default!;
        [Dependency] private IEntityManager _entityManager = default!;
        [Dependency] protected IConfigurationManager ConfigManager = default!;
        private readonly SharedTransformSystem _transformSystem;

        // <Trauma>
        public static readonly Type[] AllowedTags =
        [
            typeof(BoldItalicTag),
            typeof(BoldTag),
            typeof(BulletTag),
            typeof(ColorTag),
            typeof(HeadingTag),
            typeof(ItalicTag),
            typeof(FontTag),
        ];
        // </Trauma>

        public enum SpeechType : byte
        {
            Emote,
            Say,
            Whisper,
            Looc
        }

        /// <summary>
        ///     The total time a speech bubble stays on screen.
        /// </summary>
        private static readonly TimeSpan TotalTime = TimeSpan.FromSeconds(4);

        /// <summary>
        ///     The amount of time at the end of the bubble's life at which it starts fading.
        /// </summary>
        private static readonly TimeSpan FadeTime = TimeSpan.FromSeconds(0.25f);

        // Nebula start - Monolith (Arcane): the text is typed out letter by letter, spaces take a bit longer
        private const float RevealRunesPerSecond = 15.5f;
        private const float SpaceRevealWeight = 2.25f;
        private static readonly TimeSpan MaxRevealTime = TimeSpan.FromSeconds(4);
        protected virtual float RevealSpeedMultiplier => 1f;
        // Nebula end

        /// <summary>
        ///     The distance in world space to offset the speech bubble from the center of the entity.
        ///     i.e. greater -> higher above the mob's head.
        /// </summary>
        private const float EntityVerticalOffset = 0.5f;

        /// <summary>
        ///     The default maximum width for speech bubbles.
        /// </summary>
        public const float SpeechMaxWidth = 256;

        private readonly EntityUid _senderEntity;

        // Nebula - Monolith: Die() can be queued from several frames before it runs, the bubble must only report its death once.
        private bool _dead;

        /// <summary>
        /// The time at which this bubble will die.
        /// </summary>
        private TimeSpan _deathTime;

        // Nebula start - Monolith (Arcane)
        private readonly TimeSpan _creationTime;
        private readonly TimeSpan _revealTime;
        private readonly float _maxRevealWeight;
        private readonly List<SpeechTextReveal> _textReveals = new();
        // Nebula end

        public float VerticalOffset { get; set; }
        private float _verticalOffsetAchieved;

        public Vector2 ContentSize { get; private set; }

        // man down
        public event Action<EntityUid, SpeechBubble>? OnDied;

        public static SpeechBubble CreateSpeechBubble(SpeechType type, ChatMessage message, EntityUid senderEntity, bool showSpeaker = true) // Nebula - Monolith
        {
            switch (type)
            {
                case SpeechType.Emote:
                    return new TextSpeechBubble(message, senderEntity, "emoteBox");

                case SpeechType.Say:
                    return new FancyTextSpeechBubble(message, senderEntity, "sayBox", showSpeaker: showSpeaker); // Nebula - Monolith

                case SpeechType.Whisper:
                    return new FancyTextSpeechBubble(message, senderEntity, "whisperBox", showSpeaker: showSpeaker); // Nebula - Monolith

                case SpeechType.Looc:
                    return new TextSpeechBubble(message, senderEntity, "emoteBox", Color.FromHex("#48d1cc"));

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        public SpeechBubble(ChatMessage message, EntityUid senderEntity, string speechStyleClass, Color? fontColor = null, bool showSpeaker = true) // Nebula - Monolith
        {
            IoCManager.InjectDependencies(this);
            _senderEntity = senderEntity;
            _transformSystem = _entityManager.System<SharedTransformSystem>();

            // Use text clipping so new messages don't overlap old ones being pushed up.
            RectClipContent = true;

            var bubble = BuildBubble(message, speechStyleClass, fontColor, showSpeaker); // Nebula - Monolith
            // Nebula start - Monolith (Arcane)
            bubble.HorizontalAlignment = HAlignment.Center;
            bubble.VerticalAlignment = VAlignment.Bottom;
            // Nebula end

            AddChild(bubble);

            ForceRunStyleUpdate();

            bubble.Measure(Vector2Helpers.Infinity);
            ContentSize = bubble.DesiredSize;
            // Nebula start - Monolith (Arcane): the bubble keeps its full size while the text is typed out,
            // and stays on screen for the usual time after the text is complete.
            bubble.MinWidth = ContentSize.X;
            _creationTime = _timing.RealTime;
            _maxRevealWeight = GetMaxRevealWeight();
            _revealTime = GetRevealTime(_maxRevealWeight);
            _deathTime = _creationTime + TotalTime + _revealTime;
            UpdateTextReveal();
            // Nebula end
            _verticalOffsetAchieved = -ContentSize.Y;
        }

        protected abstract Control BuildBubble(ChatMessage message, string speechStyleClass, Color? fontColor, bool showSpeaker); // Nebula - Monolith

        protected override void FrameUpdate(FrameEventArgs args)
        {
            base.FrameUpdate(args);

            var timeLeft = _persistent ? float.MaxValue : (float)(_deathTime - _timing.RealTime).TotalSeconds; // Nebula - Monolith
            if (_entityManager.Deleted(_senderEntity) || timeLeft <= 0)
            {
                // Timer spawn to prevent concurrent modification exception.
                Timer.Spawn(0, Die);
                return;
            }

            UpdateTextReveal(); // Nebula - Monolith (Arcane)

            // Lerp to our new vertical offset if it's been modified.
            if (MathHelper.CloseToPercent(_verticalOffsetAchieved - VerticalOffset, 0, 0.1))
            {
                _verticalOffsetAchieved = VerticalOffset;
            }
            else
            {
                _verticalOffsetAchieved = MathHelper.Lerp(_verticalOffsetAchieved, VerticalOffset, 10 * args.DeltaSeconds);
            }

            if (!_entityManager.TryGetComponent<TransformComponent>(_senderEntity, out var xform) || xform.MapID != _eyeManager.CurrentEye.Position.MapId)
            {
                Modulate = Color.White.WithAlpha(0);
                return;
            }

            if (timeLeft <= FadeTime.TotalSeconds)
            {
                // Update alpha if we're fading.
                Modulate = Color.White.WithAlpha(timeLeft / (float)FadeTime.TotalSeconds);
            }
            else
            {
                // Make opaque otherwise, because it might have been hidden before
                Modulate = Color.White;
            }

            var baseOffset = 0f;

            if (_entityManager.TryGetComponent<SpeechComponent>(_senderEntity, out var speech))
                baseOffset = speech.SpeechBubbleOffset;

            var offset = (-_eyeManager.CurrentEye.Rotation).ToWorldVec() * -(EntityVerticalOffset + baseOffset);
            var worldPos = _transformSystem.GetWorldPosition(xform) + offset;

            var lowerCenter = _eyeManager.WorldToScreen(worldPos) / UIScale;
            var screenPos = lowerCenter - new Vector2(ContentSize.X / 2, ContentSize.Y + _verticalOffsetAchieved);
            // Round to nearest 0.5
            screenPos = (screenPos * 2).Rounded() / 2;
            LayoutContainer.SetPosition(this, screenPos);

            var height = MathF.Ceiling(MathHelper.Clamp(lowerCenter.Y - screenPos.Y, 0, ContentSize.Y));
            SetHeight = height;
        }

        private void Die()
        {
            if (_dead || Disposed) // Nebula - Monolith
            {
                return;
            }

            _dead = true; // Nebula - Monolith
            OnDied?.Invoke(_senderEntity, this);
        }

        // Nebula start - Monolith (Arcane): letter by letter text
        protected void SetRevealedMessage(RichTextLabel label, FormattedMessage message)
        {
            label.SetMessage(message, AllowedTags);

            var revealWeight = CountRevealWeight(message);
            if (revealWeight <= 0f)
                return;

            _textReveals.Add(new SpeechTextReveal(label, message, revealWeight, CountVisibleRunes(message, revealWeight)));
        }

        private float GetMaxRevealWeight()
        {
            var revealWeight = 0f;

            foreach (var reveal in _textReveals)
            {
                revealWeight = Math.Max(revealWeight, reveal.RevealWeight);
            }

            return revealWeight;
        }

        private TimeSpan GetRevealTime(float revealWeight)
        {
            if (revealWeight <= 0f)
                return TimeSpan.Zero;

            var seconds = revealWeight / (RevealRunesPerSecond * RevealSpeedMultiplier);
            return TimeSpan.FromSeconds(MathF.Min(seconds, (float) MaxRevealTime.TotalSeconds));
        }

        private void UpdateTextReveal()
        {
            if (_textReveals.Count == 0)
                return;

            var progress = _revealTime <= TimeSpan.Zero
                ? 1f
                : MathHelper.Clamp((float) ((_timing.RealTime - _creationTime).TotalSeconds / _revealTime.TotalSeconds), 0f, 1f);

            var visibleWeight = _maxRevealWeight * progress;

            foreach (var reveal in _textReveals)
            {
                var visibleRunes = CountVisibleRunes(reveal.Message, Math.Min(visibleWeight, reveal.RevealWeight));
                var layoutChanged = UpdateRevealLayout(reveal);
                if (visibleRunes == reveal.LastVisibleRunes && !layoutChanged)
                    continue;

                reveal.LastVisibleRunes = visibleRunes;
                var message = visibleRunes >= reveal.TotalRunes
                    ? reveal.Message
                    : CreateRevealedMessage(reveal.Message, visibleRunes, reveal.LineBreaks);
                reveal.Label.SetMessage(message, AllowedTags);
            }
        }

        private bool UpdateRevealLayout(SpeechTextReveal reveal)
        {
            var label = reveal.Label;
            var scale = label.UIScale;
            if (reveal.LayoutScale == scale)
                return false;

            label.MinWidth = 0f;
            label.MinHeight = 0f;
            reveal.LineBreaks.Clear();

            var noBreaks = new HashSet<int>();
            var previousHeight = -1f;
            foreach (var (start, end, afterNewline) in GetRevealWords(reveal.Message))
            {
                var height = MeasureRevealLabel(label, CreateRevealedMessage(reveal.Message, end, noBreaks)).Y;
                if (previousHeight >= 0f && height > previousHeight && !afterNewline)
                    reveal.LineBreaks.Add(start);

                previousHeight = height;
            }

            var fullSize = MeasureRevealLabel(label, reveal.Message);
            label.MinWidth = fullSize.X - label.Margin.SumHorizontal;
            label.MinHeight = fullSize.Y - label.Margin.SumVertical;
            reveal.LayoutScale = scale;
            return true;
        }

        private static Vector2 MeasureRevealLabel(RichTextLabel label, FormattedMessage message)
        {
            label.SetMessage(message, AllowedTags);
            label.InvalidateMeasure();
            label.Measure(Vector2Helpers.Infinity);
            return label.DesiredSize;
        }

        private static List<(int Start, int End, bool AfterNewline)> GetRevealWords(FormattedMessage message)
        {
            var words = new List<(int Start, int End, bool AfterNewline)>();
            var index = 0;
            var wordStart = -1;
            var afterNewline = false;

            foreach (var node in message.Nodes)
            {
                if (node.Name != null || node.Value.StringValue == null)
                    continue;

                foreach (var rune in node.Value.StringValue.EnumerateRunes())
                {
                    if (Rune.IsWhiteSpace(rune))
                    {
                        if (wordStart >= 0)
                        {
                            words.Add((wordStart, index, afterNewline));
                            wordStart = -1;
                            afterNewline = false;
                        }

                        if (rune.Value == '\n')
                            afterNewline = true;
                    }
                    else if (wordStart < 0)
                    {
                        wordStart = index;
                    }

                    index++;
                }
            }

            if (wordStart >= 0)
                words.Add((wordStart, index, afterNewline));

            return words;
        }

        private static float CountRevealWeight(FormattedMessage message)
        {
            var weight = 0f;

            foreach (var node in message.Nodes)
            {
                if (node.Name != null || node.Value.StringValue == null)
                    continue;

                foreach (var rune in node.Value.StringValue.EnumerateRunes())
                {
                    weight += GetRevealWeight(rune);
                }
            }

            return weight;
        }

        private static int CountVisibleRunes(FormattedMessage message, float visibleWeight)
        {
            var remaining = visibleWeight;
            var count = 0;

            foreach (var node in message.Nodes)
            {
                if (node.Name != null)
                    continue;

                var text = node.Value.StringValue;
                if (text == null || remaining <= 0f)
                    continue;

                foreach (var rune in text.EnumerateRunes())
                {
                    if (remaining <= 0f)
                        break;

                    count++;
                    remaining -= GetRevealWeight(rune);
                }
            }

            return count;
        }

        private static FormattedMessage CreateRevealedMessage(FormattedMessage message, int visibleRunes, HashSet<int> lineBreaks)
        {
            var result = new FormattedMessage(message.Count);
            var text = new StringBuilder();
            var index = 0;

            foreach (var node in message.Nodes)
            {
                if (index >= visibleRunes)
                    break;

                if (node.Name != null)
                {
                    FlushRevealedText(result, text);
                    result.AddMarkupPermissive(node.ToString());
                    continue;
                }

                foreach (var rune in (node.Value.StringValue ?? string.Empty).EnumerateRunes())
                {
                    if (index >= visibleRunes)
                        break;

                    if (lineBreaks.Contains(index++))
                        text.Append('\n');

                    text.Append(rune);
                }
            }

            FlushRevealedText(result, text);
            return result;
        }

        private static void FlushRevealedText(FormattedMessage result, StringBuilder text)
        {
            if (text.Length == 0)
                return;

            result.AddText(text.ToString());
            text.Clear();
        }

        private static float GetRevealWeight(Rune rune)
        {
            return rune.Value is ' ' or '\n' or '\t'
                ? SpaceRevealWeight
                : 1f;
        }

        private sealed class SpeechTextReveal(RichTextLabel label, FormattedMessage message, float revealWeight, int totalRunes)
        {
            public readonly RichTextLabel Label = label;
            public readonly FormattedMessage Message = message;
            public readonly float RevealWeight = revealWeight;
            public readonly int TotalRunes = totalRunes;
            public readonly HashSet<int> LineBreaks = new();
            public float LayoutScale;
            public int LastVisibleRunes = -1;
        }
        // Nebula end

        // Nebula start - Monolith: the speaker name stays above the messages until the last one is gone
        private bool _persistent;

        protected void MakePersistent()
        {
            _persistent = true;
        }

        public void SnapVerticalOffset(float offset)
        {
            _verticalOffsetAchieved = offset;
        }

        public void ReleasePersistent()
        {
            if (!_persistent)
                return;

            _persistent = false;
            _deathTime = _timing.RealTime + FadeTime;
        }
        // Nebula end

        /// <summary>
        ///     Causes the speech bubble to start fading IMMEDIATELY.
        /// </summary>
        public void FadeNow()
        {
            if (_deathTime > _timing.RealTime)
            {
                _deathTime = _timing.RealTime + FadeTime;
            }
        }

        protected FormattedMessage FormatSpeech(string message, Color? fontColor = null)
        {
            var msg = new FormattedMessage();
            if (fontColor != null)
                msg.PushColor(fontColor.Value);
            msg.AddMarkupOrThrow(message);
            return msg;
        }

        protected FormattedMessage ExtractAndFormatSpeechSubstring(ChatMessage message, string tag, Color? fontColor = null)
        {
            return FormatSpeech(SharedChatSystem.GetStringInsideTag(message, tag), fontColor);
        }

    }

    public sealed class TextSpeechBubble : SpeechBubble
    {
        protected override float RevealSpeedMultiplier => 3f; // Nebula - Monolith (Arcane): emotes and LOOC appear faster

        public TextSpeechBubble(ChatMessage message, EntityUid senderEntity, string speechStyleClass, Color? fontColor = null)
            : base(message, senderEntity, speechStyleClass, fontColor)
        {
        }

        protected override Control BuildBubble(ChatMessage message, string speechStyleClass, Color? fontColor, bool showSpeaker) // Nebula - Monolith
        {
            var label = new RichTextLabel
            {
                MaxWidth = SpeechMaxWidth,
                OutlineColorOverride = TextOutline.Default.Color,
            };

            SetRevealedMessage(label, FormatSpeech(message.WrappedMessage, fontColor)); // Nebula - Monolith (Arcane), sets AllowedTags too

            var panel = new PanelContainer
            {
                StyleClasses = { "speechBox", speechStyleClass },
                Children = { label },
                ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.SpeechBubbleBackgroundOpacity))
            };

            return panel;
        }
    }

    public sealed class FancyTextSpeechBubble : SpeechBubble
    {

        public FancyTextSpeechBubble(ChatMessage message, EntityUid senderEntity, string speechStyleClass, Color? fontColor = null, bool showSpeaker = true) // Nebula - Monolith
            : base(message, senderEntity, speechStyleClass, fontColor, showSpeaker) // Nebula - Monolith
        {
        }

        protected override Control BuildBubble(ChatMessage message, string speechStyleClass, Color? fontColor, bool showSpeaker) // Nebula - Monolith
        {
            if (!ConfigManager.GetCVar(CCVars.ChatEnableFancyBubbles))
            {
                var label = new RichTextLabel
                {
                    MaxWidth = SpeechMaxWidth,
                    OutlineColorOverride = TextOutline.Default.Color,
                };

                SetRevealedMessage(label, ExtractAndFormatSpeechSubstring(message, "BubbleContent", fontColor)); // Nebula - Monolith (Arcane), sets AllowedTags too

                var unfanciedPanel = new PanelContainer
                {
                    StyleClasses = { "speechBox", speechStyleClass },
                    Children = { label },
                    ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.SpeechBubbleBackgroundOpacity)),
                };
                return unfanciedPanel;
            }

            var bubbleHeader = new RichTextLabel
            {
                ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.SpeechBubbleSpeakerOpacity)),
                Margin = new Thickness(1, 1, 1, 1), // Nebula - Monolith: 2, 0, 2, 0 -> 1, 1, 1, 1
                OutlineColorOverride = TextOutline.Default.Color,
            };

            var bubbleContent = new RichTextLabel
            {
                ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.SpeechBubbleTextOpacity)),
                MaxWidth = SpeechMaxWidth,
                Margin = new Thickness(2, 2, 2, 2), // Nebula - Monolith: 2, 0, 2, 0 -> 2, 2, 2, 2
                StyleClasses = { "bubbleContent" },
                OutlineColorOverride = TextOutline.Default.Color,
            };

            //We'll be honest. *Yes* this is hacky. Doing this in a cleaner way would require a bottom-up refactor of how saycode handles sending chat messages. -Myr
            bubbleHeader.SetMessage(ExtractAndFormatSpeechSubstring(message, "BubbleHeader", fontColor), AllowedTags); // Trauma - added AllowedTags
            SetRevealedMessage(bubbleContent, ExtractAndFormatSpeechSubstring(message, "BubbleContent", fontColor)); // Nebula - Monolith (Arcane), sets AllowedTags too

            //As for below: Some day this could probably be converted to xaml. But that is not today. -Myr
            var mainPanel = new PanelContainer
            {
                StyleClasses = { "speechBox", speechStyleClass },
                Children = { bubbleContent },
                ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.SpeechBubbleBackgroundOpacity)),
                HorizontalAlignment = HAlignment.Center,
                // Nebula - Monolith: the header sits above in a box now, instead of over a 20 px top margin
                Margin = new Thickness(4, 0, 4, 2)
            };

            // Nebula start - Monolith: the speaker name is a separate bubble shared by consecutive messages
            if (!showSpeaker)
                return mainPanel;
            // Nebula end

            var headerPanel = new PanelContainer
            {
                StyleClasses = { "speechBox", speechStyleClass },
                Children = { bubbleHeader },
                ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.ChatFancyNameBackground) ? ConfigManager.GetCVar(CCVars.SpeechBubbleBackgroundOpacity) : 0f),
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Top
            };

            // Nebula - Monolith: PanelContainer -> vertical BoxContainer, the header above the message
            var panel = new BoxContainer
            {
                Orientation = BoxContainer.LayoutOrientation.Vertical,
                HorizontalAlignment = HAlignment.Center,
                Children = { headerPanel, mainPanel }
            };

            return panel;
        }
    }

    // Nebula start - Monolith: the speaker name above a run of messages, it stays until the last of them is gone
    public sealed class SpeakerNameSpeechBubble : SpeechBubble
    {
        public readonly List<SpeechBubble> Members = new();

        public SpeakerNameSpeechBubble(ChatMessage message, EntityUid senderEntity, string speechStyleClass)
            : base(message, senderEntity, speechStyleClass)
        {
            MakePersistent();
        }

        protected override Control BuildBubble(ChatMessage message, string speechStyleClass, Color? fontColor, bool showSpeaker)
        {
            var header = new RichTextLabel
            {
                ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.SpeechBubbleSpeakerOpacity)),
                Margin = new Thickness(1, 1, 1, 1),
                OutlineColorOverride = TextOutline.Default.Color,
            };
            header.SetMessage(ExtractAndFormatSpeechSubstring(message, "BubbleHeader", fontColor), AllowedTags);

            return new PanelContainer
            {
                StyleClasses = { "speechBox", speechStyleClass },
                Children = { header },
                ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.ChatFancyNameBackground) ? ConfigManager.GetCVar(CCVars.SpeechBubbleBackgroundOpacity) : 0f),
                HorizontalAlignment = HAlignment.Center,
            };
        }

        protected override void FrameUpdate(FrameEventArgs args)
        {
            // Sit right on top of the highest message of the run.
            if (Members.Count > 0)
            {
                var top = 0f;
                foreach (var member in Members)
                {
                    top = MathF.Max(top, member.VerticalOffset + member.ContentSize.Y);
                }

                VerticalOffset = top;
            }

            base.FrameUpdate(args);
        }
    }
    // Nebula end
}
