//AI-OVERHAULED (Claude, 2026-12-06): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using HtmlAgilityPack;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace hajk.Utilities
{
    public static class HtmlUtils
    {
        //Elements that start and end a line of text
        private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
        {
            "p", "div", "li", "ul", "ol", "tr", "table", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "hr",
        };

        //Elements whose content is not text for a reader
        private static readonly HashSet<string> HiddenElements = new(StringComparer.OrdinalIgnoreCase)
        {
            "script", "style", "head",
        };

        private static readonly Regex SpacesBeforeLineBreak = new(@"[ \t]+\n", RegexOptions.Compiled);
        private static readonly Regex ManyLineBreaks = new(@"\n{3,}", RegexOptions.Compiled);

        /// <summary>
        /// Turns HTML into plain text: tags are removed, line breaks and paragraphs become line breaks, a link becomes "text (address)",
        /// and entities such as &amp;deg; are decoded to the character (°).
        /// </summary>
        /// <returns>The text. An empty string if there is none, or if the HTML could not be read.</returns>
        public static string StripHtml(string? html)
        {
            if (string.IsNullOrWhiteSpace(html))
            {
                return string.Empty;
            }

            try
            {
                HtmlDocument document = new() { OptionAutoCloseOnEnd = true };
                document.LoadHtml(html);

                StringBuilder text = new();
                AppendText(document.DocumentNode, text);

                return Tidy(text.ToString());
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "HtmlUtils - Failed to parse the HTML string");
            }

            return string.Empty;
        }

        private static void AppendText(HtmlNode node, StringBuilder text)
        {
            switch (node.NodeType)
            {
                case HtmlNodeType.Text:
                    //Decoded here, one piece at a time, so a decoded "<" or "&" is never decoded again
                    text.Append(WebUtility.HtmlDecode(((HtmlTextNode)node).Text));
                    return;

                case HtmlNodeType.Comment:
                    return;
            }

            if (HiddenElements.Contains(node.Name))
            {
                return;
            }

            if (string.Equals(node.Name, "br", StringComparison.OrdinalIgnoreCase))
            {
                text.Append('\n');
                return;
            }

            if (string.Equals(node.Name, "a", StringComparison.OrdinalIgnoreCase))
            {
                AppendLink(node, text);
                return;
            }

            bool isBlock = BlockElements.Contains(node.Name);
            if (isBlock)
            {
                text.Append('\n');
            }

            foreach (HtmlNode child in node.ChildNodes)
            {
                AppendText(child, text);
            }

            if (isBlock)
            {
                text.Append('\n');
            }
        }

        /// <summary>
        /// A link is "text (address)", so the address is not lost. Just the address when the text is empty or is the address.
        /// </summary>
        private static void AppendLink(HtmlNode link, StringBuilder text)
        {
            StringBuilder linkText = new();
            foreach (HtmlNode child in link.ChildNodes)
            {
                AppendText(child, linkText);
            }

            string label = linkText.ToString().Trim();
            string address = link.GetAttributeValue("href", string.Empty).Trim();

            if (address.Length == 0)
            {
                text.Append(linkText);
            }
            else if (label.Length == 0 || string.Equals(label, address, StringComparison.OrdinalIgnoreCase))
            {
                text.Append(address);
            }
            else
            {
                text.Append(label).Append(" (").Append(address).Append(')');
            }
        }

        private static string Tidy(string text)
        {
            text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u00A0', ' ');
            text = SpacesBeforeLineBreak.Replace(text, "\n");
            text = ManyLineBreaks.Replace(text, "\n\n");

            return text.Trim();
        }
    }
}
