using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed class PopupDetails(PopupContent content, Action<PopupContent.Button> run, bool keyboard = false)
{
    private const double LineHeight = 18;

    internal FrameworkElement Draw(bool expanded, Action? toggle = null, Task<BitmapSource?>? picture = null)
    {
        var body = V(7);
        var said = new List<string> { content.Title };
        foreach (var block in content.Blocks)
        {
            switch (block)
            {
                case PopupContent.TextBlock text:
                    var parts = PopupText.Parse(text);
                    var plain = string.Concat(parts.Select(p => p.Text));
                    said.Add(plain);
                    var rendered = Markdown(parts, plain);
                    body.Children.Add(toggle is null ? rendered : new BodyText(rendered,
                        new PDButton(expanded ? "Show less" : "Show more", toggle, "", PDButtonKind.Plain, small: true)
                        { Focusable = keyboard, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0) }, expanded));
                    break;
                case PopupContent.KeyValueBlock kv:
                    var table = new Grid();
                    table.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MaxWidth = 150 });
                    table.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                    foreach (var (key, value) in kv.Rows)
                    {
                        var row = table.RowDefinitions.Count;
                        table.RowDefinitions.Add(new() { Height = GridLength.Auto });
                        Put(Said(key, PDFont.Meta, PDColor.SecondaryInk, wrap: true).Margin(0, 0, 12, 2), 0);
                        Put(Said(value, PDFont.Body, wrap: true).Margin(0, 0, 0, 2), 1);

                        void Put(TextBlock words, int column)
                        {
                            Grid.SetRow(words, row);
                            Grid.SetColumn(words, column);
                            table.Children.Add(words);
                        }
                    }
                    body.Children.Add(table);
                    break;
                case PopupContent.ProgressBlock progress:
                    var bar = new PDUsageBar(progress.Value * 100, PopupView.Role(content))
                        .Named(progress.Label ?? progress.Value.ToString("P0"));
                    body.Children.Add(V(4, bar, progress.Label is null ? null : Said(progress.Label, PDFont.Meta, PDColor.SecondaryInk, wrap: true)));
                    break;
                case PopupContent.BadgeBlock badge:
                    var pill = Box(Said(badge.Text, PDFont.SmallStrong, wrap: true),
                        PDColor.RolePill(PopupView.Role(content)), PDRadius.Chip, 7, 2);
                    pill.HorizontalAlignment = HorizontalAlignment.Left;
                    body.Children.Add(pill);
                    break;
            }
        }
        var tags = PopupContent.UnsaidTags(content.Tags, said);
        if (tags.Count > 0)
            body.Children.Add(new PDFlow(4, [.. tags.Select(tag => Box(Said(tag, PDFont.Small, PDColor.SecondaryInk, wrap: true),
                PDColor.Soft, PDRadius.Chip, 6, 1))]));

        if (content.Attachment is { } file)
        {
            var line = Said("", PDFont.Meta, PDColor.SecondaryInk, wrap: true);
            line.FlowDirection = Direction(file.Label);
            var label = new Run(file.Label);
            if (file.Url is { } url && SafeOpen.IsAllowed(url)) line.Inlines.Add(Link(url, label));
            else line.Inlines.Add(label);
            body.Children.Add(Fill(line, left: Icon(PDGlyph.Link, 12, PDColor.SecondaryInk).Margin(0, 0, 6)));
        }

        if (picture is { IsCompletedSuccessfully: true, Result: { } image })
            body.Children.Add(new Image { Source = image, MaxHeight = 180, MaxWidth = 320, Stretch = System.Windows.Media.Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left }.Named(content.Attachment?.Label ?? "Attachment"));

        return body;
    }

    private TextBlock Markdown(IReadOnlyList<PopupText.Part> parts, string plain)
    {
        var text = Said("", PDFont.Body, wrap: true);
        text.FlowDirection = Direction(plain);
        text.LineHeight = LineHeight;
        text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        var footer = PopupContent.FooterStart(plain) ?? int.MaxValue;
        var pos = 0;
        Hyperlink? link = null;
        foreach (var part in parts)
        {
            if (part.Link is not { } url) link = null;
            else if (link?.NavigateUri != url)
            {
                link = Link(url);
                text.Inlines.Add(link);
            }
            var main = Math.Clamp(footer - pos, 0, part.Text.Length);
            if (main > 0) Add(part.Text[..main], false);
            if (main < part.Text.Length) Add(part.Text[main..], true);
            pos += part.Text.Length;

            void Add(string words, bool quiet)
            {
                var span = new Run(words);
                if (quiet)
                {
                    span.FontSize = PDFont.Small.Size;
                    if (link is null) span.SetResourceReference(TextElement.ForegroundProperty, PDColor.SecondaryInk);
                }
                if (part.Style.HasFlag(PopupText.Style.Bold)) span.FontWeight = FontWeights.Bold;
                if (part.Style.HasFlag(PopupText.Style.Italic)) span.FontStyle = FontStyles.Italic;
                if (part.Style.HasFlag(PopupText.Style.Code))
                {
                    span.FontFamily = PDFont.MonoFamily;
                    span.FlowDirection = FlowDirection.LeftToRight;
                }
                (link?.Inlines ?? text.Inlines).Add(span);
            }
        }
        return text;
    }

    private Hyperlink Link(Uri url, Inline? words = null)
    {
        var link = new Hyperlink { Focusable = keyboard, NavigateUri = url, ToolTip = url.IdnHost };
        link.SetResourceReference(TextElement.ForegroundProperty, PDColor.Accent);
        if (words is not null) link.Inlines.Add(words);
        link.Click += (_, _) =>
        {
            if (SafeOpen.IsAllowed(url)) run(new("link", "Open", new Core.PopupAction.Open(url)));
        };
        return link;
    }

    /// <summary>Measure real wrapped lines so any clipped body has a way to read the rest.</summary>
    private sealed class BodyText : Panel
    {
        private const double Limit = 8 * LineHeight;
        private readonly Border _clip;
        private readonly TextBlock _text;
        private readonly PDButton _more;
        private readonly bool _expanded;
        private double _height;
        private bool _long;

        internal BodyText(TextBlock text, PDButton more, bool expanded)
        {
            (_text, _more, _expanded) = (text, more, expanded);
            _clip = new Border { Child = text, ClipToBounds = true };
            Children.Add(_clip);
            Children.Add(more);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var unbounded = new Size(availableSize.Width, double.PositiveInfinity);
            _text.Measure(unbounded);
            var full = _text.DesiredSize.Height;
            _long = full > Limit + 0.5;
            _height = _expanded ? full : Math.Min(full, Limit);
            _clip.Measure(new Size(availableSize.Width, _height));
            _more.Visibility = _long ? Visibility.Visible : Visibility.Collapsed;
            _more.Measure(unbounded);
            return new Size(Math.Max(_clip.DesiredSize.Width, _more.DesiredSize.Width), _height + _more.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            _clip.Arrange(new Rect(0, 0, finalSize.Width, _height));
            if (_long) _more.Arrange(new Rect(0, _height, Math.Min(finalSize.Width, _more.DesiredSize.Width), _more.DesiredSize.Height));
            return finalSize;
        }
    }
}
