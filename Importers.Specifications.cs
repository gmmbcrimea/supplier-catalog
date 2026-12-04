using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace SupplierCatalog;

internal static partial class Importers
{
    private const string SpecificationHeading =
        @"^(?:(?:все|основные|технические|дополнительные)\s+)?(?:характеристики|параметры|особенности|(?:technical\s+)?specifications?|tech(?:nical)?\s+specs|technical details|dimensions|dimensiones|especificaciones(?:\s+y\s+compatibilidad)?)(?:\s+(?:товара|препарата)\b.*)?[:\s]*$";
    private const string SpecificationScope =
        @"(?:^|[-_\s])(?:specifications?|specs|(?:short|product)?characteristics?|product[-_ ](?:short[-_ ]|detail[-_ ])?properties|properties[-_ ]block|product[-_ ]classification|content[-_ ]features|tech[-_ ]specs|keyfeatures)(?:$|[-_\s]|Block(?:$|[-_\s]))";
    private const string ParameterLabel = @"(?:^|[-_\s])(?:label|name|title|key|term)(?:$|[-_\s])";
    private const string ParameterValue = @"(?:^|[-_\s])(?:values?(?:Cell)?|data|definition|property[-_]+content)(?:$|[-_\s])";
    private const string NonSpecification =
        @"^(?:(?:в наличии|нет в наличии|под заказ)\b|(?:цена|наличие|доставка|самовывоз|рейтинг|отзывы|продавец)(?:[:\s]|$))";

    private static IEnumerable<string> VisibleSpecifications(HtmlDocument document)
    {
        var root = document.DocumentNode;
        var scopes = new HashSet<HtmlNode>();
        var specificationPanels = new HashSet<HtmlNode>();
        var pairedLists = new HashSet<HtmlNode>();
        foreach (var node in root.Descendants())
        {
            if (node.Name is not ("div" or "section" or "article" or "ul" or "dl" or "table" or "details")
                && !IsHeading(node) && node.GetAttributeValue("role", "") != "tab") continue;
            if (node.Ancestors().Any(parent => parent.Name is "header" or "footer" or "nav" or "template" or "aside"))
                continue;

            var title = node.GetAttributeValue("aria-label", "");
            if (Matches(Markup(node), SpecificationScope) || Matches(title, SpecificationHeading))
                scopes.Add(node);
            if (node.GetAttributeValue("role", "") == "tab" && Matches(Clean(node.InnerText), SpecificationHeading))
            {
                var panelId = node.GetAttributeValue("aria-controls", "");
                if (panelId.Length > 0 && document.GetElementbyId(panelId) is { } panel)
                {
                    scopes.Add(panel);
                    specificationPanels.Add(panel);
                }
            }
            if (!IsHeading(node) || !Matches(Clean(node.InnerText), SpecificationHeading)) continue;
            var siblings = FollowingElements(node).TakeWhile(next => !IsHeading(next)).Take(3).ToArray();
            if (siblings.FirstOrDefault() is { Name: "ul" or "ol" } list) pairedLists.Add(list);
            foreach (var sibling in siblings)
                if (sibling.Name is "table" or "dl" or "ul" or "ol" or "div") scopes.Add(sibling);
        }
        foreach (var row in root.Descendants("li").Where(node => Matches(Markup(node),
            @"(?:^|\s)product-properties-item(?:\s|$)")))
            scopes.Add(row);

        const string activePanel = @"(?:^|[-_\s])(?:is-)?active(?:$|[-_\s])";
        var otherPanels = root.SelectNodes("//*[@role='tabpanel']")?.GroupBy(panel => panel.ParentNode)
            .SelectMany(group => group.Any(panel => Matches(Markup(panel), activePanel))
                ? group.Where(panel => !specificationPanels.Contains(panel) && !Matches(Markup(panel), activePanel))
                : []).ToHashSet() ?? [];
        var seen = new HashSet<HtmlNode>();
        foreach (var scope in scopes)
        foreach (var row in scope.DescendantsAndSelf())
        {
            if (!seen.Add(row) || row.Name is not ("tr" or "dt" or "li" or "div")) continue;
            if (otherPanels.Count > 0 && row.Ancestors().Any(otherPanels.Contains)) continue;
            if (row.Ancestors().TakeWhile(ancestor => ancestor != scope).Any(ancestor =>
                ancestor.Name is "nav" or "aside" or "footer" or "script" or "style" or "template")) continue;
            var (name, value) = ReadParameter(row, row.ParentNode is { } parent &&
                (pairedLists.Contains(parent) || parent.GetAttributeValue("data-testid", "") == "properties-block"));
            if (name.Length > 0 && name.Length <= 120 && value.Length <= 500 &&
                !Matches(name, NonSpecification) && !Matches(value, @"^(?:под заказ|нет в наличии|в наличии)\b"))
                yield return Specification(name, value, "");
        }
    }

    private static (string Name, string Value) ReadParameter(HtmlNode row, bool propertyList = false)
    {
        var children = row.ChildNodes.Where(node => node.NodeType == HtmlNodeType.Element &&
            node.Name is not ("img" or "svg" or "script" or "style") &&
            !(Matches(Markup(node), @"(?:^|[-_\s])(?:separator|delimiter|divider)(?:$|[-_\s])") &&
              string.IsNullOrWhiteSpace(node.InnerText))).Take(9).ToArray();
        if (row.Name == "dt")
        {
            var values = FollowingElements(row).TakeWhile(next => next.Name == "dd").Select(ParameterText);
            return (Clean(row.InnerText), string.Join(", ", values));
        }
        if (row.Name == "tr")
            return children is [var first, var second] && first.Name is "th" or "td" && second.Name == "td" &&
                first.GetAttributeValue("colspan", 1) == 1 && second.GetAttributeValue("colspan", 1) == 1
                ? (Clean(Regex.Replace(first.InnerText, @"\{\{Footnote\.[^{}]+\}\}", "")), ParameterText(second)) : ("", "");
        if (row.Name == "li" && children.Length <= 1)
        {
            var text = Clean(row.InnerText);
            var colon = text.IndexOf(':');
            if (colon > 0 && !row.Descendants().Any(child => child.Name is "li" or "button" or "input"))
                return (text[..colon], text[(colon + 1)..]);
        }
        if (children.Length is < 2 or > 8) return ("", "");
        if (propertyList && row.Name == "li" && children is [var term, var data] && term.Name is "span" or "strong")
            return (ParameterText(term), ParameterText(data));
        var hasLabel = Matches(Markup(children[0]), ParameterLabel);
        var simulatedTable = Matches(Markup(row), @"(?:^|\s)table--tr(?:$|\s)") &&
            children.All(cell => Matches(Markup(cell), @"(?:^|\s)table--td(?:$|\s)"));
        if (!hasLabel && !simulatedTable) return ("", "");
        var name = Clean(string.Join(" ", children[0].Descendants("#text").Where(text =>
            !text.Ancestors().TakeWhile(parent => parent != children[0]).Any(parent =>
                parent.Name is "svg" or "button" || parent.GetAttributeValue("role", "") == "tooltip" ||
                Matches(Markup(parent), @"(?:^|[-_\s])tooltip(?:$|[-_\s])")))
            .Select(text => text.InnerText)));
        if (children.Length == 2)
        {
            var value = Matches(Markup(children[1]), ParameterValue) ? children[1] :
                children[1].ChildNodes.FirstOrDefault(child => Matches(Markup(child), ParameterValue));
            if (hasLabel && value is not null) return (name, ParameterText(value));
            if (simulatedTable || (hasLabel && Matches(Markup(row), @"(?:^|\s)keyfeature__wrapper(?:$|\s)")))
                return (name, ParameterText(children[1]));
        }
        return hasLabel && name.EndsWith(':')
            ? (name, string.Join(" ", children.Skip(1).Select(child => Clean(child.InnerText)).Where(text => text.Length > 0)))
            : ("", "");
    }

    private static string ParameterText(HtmlNode node)
    {
        var buffer = new StringBuilder();
        void Append(HtmlNode child)
        {
            if (child.Name is "svg" or "script" or "style" or "button" || child.GetAttributeValue("role", "") == "tooltip")
                return;
            if (child is HtmlTextNode text)
            {
                buffer.Append(text.Text.Replace('\r', ' ').Replace('\n', ' '));
                return;
            }
            if (child.Name is "div" or "p" or "li" or "br") buffer.Append('\n');
            foreach (var descendant in child.ChildNodes) Append(descendant);
            if (child.Name is "div" or "p" or "li") buffer.Append('\n');
        }
        Append(node);
        return string.Join("; ", buffer.ToString().Split('\n').Select(Clean).Where(part => part.Length > 0));
    }

    private static bool IsHeading(HtmlNode node) => node.Name is "h2" or "h3" or "h4" or "summary";

    private static IEnumerable<HtmlNode> FollowingElements(HtmlNode node)
    {
        for (var sibling = node.NextSibling; sibling is not null; sibling = sibling.NextSibling)
            if (sibling.NodeType == HtmlNodeType.Element) yield return sibling;
    }

    private static string Markup(HtmlNode node) => string.Join(" ", node.GetAttributeValue("id", ""),
        node.GetAttributeValue("class", ""), node.GetAttributeValue("data-testid", ""));

    private static bool Matches(string text, string pattern) =>
        Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
