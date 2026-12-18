using System.Collections.ObjectModel;
using System.Net;
using System.Windows;
using System.Windows.Input;

namespace AppRoute.UI;

public partial class DomainsEditorWindow : Window
{
    private readonly ObservableCollection<string> domains = [];

    public DomainsEditorWindow(string appName, IEnumerable<string> initialDomains)
    {
        InitializeComponent();
        DarkTitleBarHelper.Apply(this);

        HeaderTitle.Text = $"// DOMAIN FILTER FOR {appName.ToUpperInvariant()}";

        foreach (var d in initialDomains)
        {
            var cleaned = NormalizeDomainToken(d);
            if (!string.IsNullOrWhiteSpace(cleaned) && !domains.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                domains.Add(cleaned);
        }

        DomainsList.ItemsSource = domains;
        UpdateState();
        Loaded += (_, _) => DomainInput.Focus();
    }

    public IReadOnlyList<string> ResultDomains => domains.ToList();

    private void DomainInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            AddFromInput();
        }
    }

    private void AddButton_Click(object sender, RoutedEventArgs e) => AddFromInput();

    private void AddFromInput()
    {
        ValidationMessage.Visibility = Visibility.Collapsed;
        var raw = DomainInput.Text;
        if (string.IsNullOrWhiteSpace(raw)) return;

        var tokens = raw.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var invalid = new List<string>();
        var addedAny = false;

        foreach (var token in tokens)
        {
            var normalized = NormalizeDomainToken(token);
            if (!IsValidDomainPattern(normalized))
            {
                invalid.Add(token);
                continue;
            }
            if (!domains.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                domains.Add(normalized);
                addedAny = true;
            }
        }

        if (invalid.Count > 0)
        {
            ValidationMessage.Text = $"Invalid domain pattern(s): {string.Join(", ", invalid)}. Use domain names like example.com or *.example.com (IP addresses are not allowed).";
            ValidationMessage.Visibility = Visibility.Visible;
        }
        else if (addedAny)
        {
            DomainInput.Clear();
        }
        else
        {
            DomainInput.Clear();
        }

        UpdateState();
    }

    private void RemoveDomainItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string domain })
        {
            domains.Remove(domain);
            UpdateState();
        }
    }

    private void ClearAllButton_Click(object sender, RoutedEventArgs e)
    {
        domains.Clear();
        ValidationMessage.Visibility = Visibility.Collapsed;
        UpdateState();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(DomainInput.Text))
        {
            AddFromInput();
            if (ValidationMessage.Visibility == Visibility.Visible)
                return;
        }
        DialogResult = true;
        Close();
    }

    private void UpdateState()
    {
        EmptyStateText.Visibility = domains.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountLabel.Text = domains.Count == 0
            ? "All traffic (0 filters)"
            : domains.Count == 1
                ? "1 domain filter"
                : $"{domains.Count} domain filters";
    }

    private static string NormalizeDomainToken(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        if (s.StartsWith("https://", StringComparison.Ordinal)) s = s[8..];
        else if (s.StartsWith("http://", StringComparison.Ordinal)) s = s[7..];
        var slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        return s.TrimEnd('.');
    }

    private static bool IsValidDomainPattern(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw;
        if (text.StartsWith("*.", StringComparison.Ordinal)) text = text[2..];
        else if (text.StartsWith('.')) text = text[1..];
        if (text.Length is < 1 or > 253) return false;
        if (text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@' or '*' or ':'))
            return false;
        if (IPAddress.TryParse(text, out _)) return false;
        return true;
    }
}
