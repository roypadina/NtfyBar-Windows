using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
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
                    var rendered = NewBody(plain, PDFont.Body, PDColor.Ink, 0);
                    void Render(int length) => RenderParts(rendered.Inlines, parts, plain, length, run, keyboard, links: !content.IsPreview);
                    Render(plain.Length);
                    body.Children.Add(toggle is null ? rendered : new BodyText(rendered,
                        new PDButton(expanded ? "Show less" : "Show more", toggle, "", PDButtonKind.Plain, small: true)
                        { Focusable = keyboard, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0) }
                            .Color(Control.ForegroundProperty, PDColor.Accent), expanded, plain, Render));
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
                PDColor.Stroke, PDRadius.Chip, 6, 1))]));

        if (content.Attachment is { } file)
        {
            var line = Said("", PDFont.Meta, PDColor.SecondaryInk, wrap: true);
            line.FlowDirection = Direction(file.Label);
            var label = new Run(file.Label);
            var url = !content.IsPreview && file.Url is { } uri && SafeOpen.IsAllowed(uri) ? uri : null;
            if (url is not null)
            {
                var link = Link(url, run, keyboard);
                link.TextDecorations = null;
                link.Inlines.Add(label);
                line.Inlines.Add(link);
            }
            else line.Inlines.Add(label);
            body.Children.Add(Fill(line, left: Icon("\uE723", 12, url is null ? PDColor.SecondaryInk : PDColor.Accent).Margin(0, 0, 6)));
        }

        if (picture is { IsCompletedSuccessfully: true, Result: { } image })
            body.Children.Add(new Image { Source = image, MaxHeight = 180, MaxWidth = 320, Stretch = System.Windows.Media.Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left }.Named(content.Attachment?.Label ?? "Attachment"));

        return body;
    }

    internal static FrameworkElement MessageText(string body, bool markdown,
        bool selectable = false, PDFont? font = null, string ink = PDColor.SecondaryInk, Action<PopupContent.Button>? linkAction = null)
    {
        var type = font ?? PDFont.Body;
        if (!markdown) return selectable ? new PDSelectable(body, type, ink) : Said(body, type, ink, lines: 2);
        var parts = PopupText.Parse(new(body, markdown));
        var plain = string.Concat(parts.Select(p => p.Text));
        if (!selectable)
        {
            var text = NewBody(plain, type, ink, lines: 2);
            RenderParts(text.Inlines, parts, plain, plain.Length, linkAction ?? OpenLink, keyboard: true);
            return text;
        }

        var paragraph = new Paragraph { Margin = new Thickness(0) };
        RenderParts(paragraph.Inlines, parts, plain, plain.Length, linkAction ?? OpenLink, keyboard: true);
        // A document has its own font, and a RichTextBox gives its page 5 points on each side.
        var document = new FlowDocument(paragraph) { PagePadding = new Thickness(0), FontFamily = type.Family, FontSize = type.Size, FontWeight = type.Weight };
        return new RichTextBox(document)
        {
            Margin = new Thickness(-5, 0, -5, 0),
            FontFamily = type.Family, FontSize = type.Size, FontWeight = type.Weight,
            FlowDirection = Direction(plain), IsReadOnly = true, IsDocumentEnabled = true,
            Background = Brushes.Transparent, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        }.Color(Control.ForegroundProperty, ink);
    }

    private static void OpenLink(PopupContent.Button link)
    {
        if (link.Action is Core.PopupAction.Open(var url) && SafeOpen.IsAllowed(url)) Shell.Browse(url.AbsoluteUri);
    }

    private static TextBlock NewBody(string plain, PDFont font, string ink, int lines)
    {
        var text = Said("", font, ink, wrap: true, lines: lines);
        text.FlowDirection = Direction(plain);
        if (lines == 0)
        {
            text.LineHeight = LineHeight;
            text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        }
        return text;
    }

    private static void RenderParts(InlineCollection inlines, IReadOnlyList<PopupText.Part> parts, string plain, int length,
        Action<PopupContent.Button> run, bool keyboard, bool links = true)
    {
        inlines.Clear();
        var footer = PopupContent.FooterStart(plain) ?? int.MaxValue;
        var pos = 0;
        Hyperlink? link = null;
        foreach (var part in parts)
        {
            if (pos >= length) break;
            var value = part.Text[..Math.Min(part.Text.Length, length - pos)];
            if (!links || part.Link is not { } url) link = null;
            else if (link?.NavigateUri != url)
            {
                link = Link(url, run, keyboard);
                inlines.Add(link);
            }
            var main = Math.Clamp(footer - pos, 0, value.Length);
            if (main > 0) Add(value[..main], false);
            if (main < value.Length) Add(value[main..], true);
            pos += value.Length;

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
                (link?.Inlines ?? inlines).Add(span);
            }
        }
        if (length < plain.Length) inlines.Add(new Run("…"));
    }

    private static Hyperlink Link(Uri url, Action<PopupContent.Button> run, bool keyboard)
    {
        var link = new Hyperlink { Focusable = keyboard, NavigateUri = url, ToolTip = url.IdnHost };
        link.SetResourceReference(TextElement.ForegroundProperty, PDColor.Accent);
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
        private readonly string _plain;
        private readonly Action<int> _render;
        private double _width = double.NaN;
        private Size _size;

        internal BodyText(TextBlock text, PDButton more, bool expanded, string plain, Action<int> render)
        {
            (_text, _more, _expanded, _plain, _render) = (text, more, expanded, plain, render);
            _clip = new Border { Child = text, ClipToBounds = true };
            Children.Add(_clip);
            Children.Add(more);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var unbounded = new Size(availableSize.Width, double.PositiveInfinity);
            if (_width != availableSize.Width)
            {
                _width = availableSize.Width;
                _render(_plain.Length);
                _text.Measure(unbounded);
                _long = _text.DesiredSize.Height > Limit + 0.5;
                if (_long && !_expanded)
                {
                    // Measure a formatted prefix including the ellipsis. This also covers explicit line breaks.
                    var boundaries = StringInfo.ParseCombiningCharacters(_plain);
                    var low = 0;
                    var high = boundaries.Length - 1;
                    var end = 0;
                    while (low <= high)
                    {
                        var middle = (low + high) / 2;
                        var length = _plain[..boundaries[middle]].TrimEnd().Length;
                        _render(length);
                        _text.Measure(unbounded);
                        if (_text.DesiredSize.Height <= Limit + 0.5)
                        {
                            end = length;
                            low = middle + 1;
                        }
                        else high = middle - 1;
                    }
                    _render(end);
                    _text.Measure(unbounded);
                }
                _size = _text.DesiredSize;
            }
            _height = _size.Height;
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
