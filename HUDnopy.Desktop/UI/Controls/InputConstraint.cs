// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/InputConstraint.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Attached WPF input constraint behavior for numeric, HEX color, and URL TextBoxes.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HUDnopy;

/// <summary>
/// Supported input validation modes for <see cref="InputConstraint"/>.
/// </summary>
public enum InputConstraintMode
{
    None,
    Int,
    UDecimal,
    Decimal,
    HexColor,
    Url,
    NoWhitespace
}

/// <summary>
/// Attached WPF behavior that restricts <see cref="System.Windows.Controls.TextBox"/> input
/// to its expected data format on typing, paste, and focus loss.
/// </summary>
public static class InputConstraint
{
    public static readonly DependencyProperty ModeProperty =
        DependencyProperty.RegisterAttached(
            "Mode",
            typeof(InputConstraintMode),
            typeof(InputConstraint),
            new PropertyMetadata(InputConstraintMode.None, OnModeChanged));

    public static readonly DependencyProperty MinProperty =
        DependencyProperty.RegisterAttached(
            "Min",
            typeof(double),
            typeof(InputConstraint),
            new PropertyMetadata(double.NaN));

    public static readonly DependencyProperty MaxProperty =
        DependencyProperty.RegisterAttached(
            "Max",
            typeof(double),
            typeof(InputConstraint),
            new PropertyMetadata(double.NaN));

    public static readonly DependencyProperty AllowEmptyProperty =
        DependencyProperty.RegisterAttached(
            "AllowEmpty",
            typeof(bool),
            typeof(InputConstraint),
            new PropertyMetadata(false));

    public static InputConstraintMode GetMode(DependencyObject obj) => (InputConstraintMode)obj.GetValue(ModeProperty);
    public static void SetMode(DependencyObject obj, InputConstraintMode value) => obj.SetValue(ModeProperty, value);

    public static double GetMin(DependencyObject obj) => (double)obj.GetValue(MinProperty);
    public static void SetMin(DependencyObject obj, double value) => obj.SetValue(MinProperty, value);

    public static double GetMax(DependencyObject obj) => (double)obj.GetValue(MaxProperty);
    public static void SetMax(DependencyObject obj, double value) => obj.SetValue(MaxProperty, value);

    public static bool GetAllowEmpty(DependencyObject obj) => (bool)obj.GetValue(AllowEmptyProperty);
    public static void SetAllowEmpty(DependencyObject obj, bool value) => obj.SetValue(AllowEmptyProperty, value);

    private static void OnModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not System.Windows.Controls.TextBox tb)
            return;

        tb.PreviewTextInput -= OnPreviewTextInput;
        tb.PreviewKeyDown -= OnPreviewKeyDown;
        tb.PreviewDrop -= OnPreviewDrop;
        tb.TextChanged -= OnTextChanged;
        tb.LostFocus -= OnLostFocus;
        System.Windows.DataObject.RemovePastingHandler(tb, OnPasting);

        var mode = (InputConstraintMode)e.NewValue;
        if (mode is InputConstraintMode.None or InputConstraintMode.Url or InputConstraintMode.NoWhitespace)
            InputMethod.SetIsInputMethodEnabled(tb, true);

        if (mode == InputConstraintMode.None)
            return;

        if (mode is not (InputConstraintMode.Url or InputConstraintMode.NoWhitespace))
            InputMethod.SetIsInputMethodEnabled(tb, false);

        if (mode == InputConstraintMode.HexColor && tb.MaxLength == 0)
            tb.MaxLength = 7;

        tb.PreviewTextInput += OnPreviewTextInput;
        tb.PreviewKeyDown += OnPreviewKeyDown;
        tb.PreviewDrop += OnPreviewDrop;
        tb.TextChanged += OnTextChanged;
        tb.LostFocus += OnLostFocus;
        System.Windows.DataObject.AddPastingHandler(tb, OnPasting);
    }

    private static readonly HashSet<System.Windows.Controls.TextBox> _sanitizingBoxes = new();

    private static bool AllowsNegativeInt(System.Windows.Controls.TextBox tb)
    {
        double min = GetMin(tb);
        return double.IsNaN(min) || min < 0;
    }

    private static void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Space)
            e.Handled = true;
    }

    private static bool TryGetDragOrPasteText(System.Windows.IDataObject data, out string raw)
    {
        if (data.GetDataPresent(System.Windows.DataFormats.UnicodeText))
        {
            raw = data.GetData(System.Windows.DataFormats.UnicodeText) as string ?? "";
            return true;
        }
        if (data.GetDataPresent(System.Windows.DataFormats.Text))
        {
            raw = data.GetData(System.Windows.DataFormats.Text) as string ?? "";
            return true;
        }
        raw = "";
        return false;
    }

    private static void OnPreviewDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb)
            return;

        if (tb.IsReadOnly)
        {
            e.Handled = true;
            return;
        }

        if (!TryGetDragOrPasteText(e.Data, out string raw))
        {
            e.Handled = true;
            return;
        }

        string current = tb.Text ?? "";
        int selStart = Math.Clamp(tb.SelectionStart, 0, current.Length);
        int selLen = Math.Clamp(tb.SelectionLength, 0, current.Length - selStart);
        int dropIndex = tb.GetCharacterIndexFromPoint(e.GetPosition(tb), snapToText: true);
        if (dropIndex >= 0 && (selLen == 0 || dropIndex < selStart || dropIndex > selStart + selLen))
        {
            selStart = dropIndex;
            selLen = 0;
        }

        string trimmed = raw.Trim();
        var mode = GetMode(tb);
        bool allowNeg = AllowsNegativeInt(tb);
        string candidate = current.Remove(selStart, selLen).Insert(selStart, trimmed);
        if (!IsAllowedCandidate(candidate, mode, allowNeg))
        {
            e.Handled = true;
            return;
        }

        if (!string.Equals(raw, trimmed, StringComparison.Ordinal))
        {
            e.Handled = true;
            tb.SelectionStart = selStart;
            tb.SelectionLength = selLen;
            string insert = trimmed;
            if (tb.MaxLength > 0)
            {
                int available = Math.Max(0, tb.MaxLength - (current.Length - selLen));
                if (insert.Length > available)
                    insert = insert[..available];
            }
            tb.SelectedText = insert;
            tb.CaretIndex = selStart + insert.Length;
        }
    }

    private static void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb || _sanitizingBoxes.Contains(tb))
            return;

        var mode = GetMode(tb);
        bool allowNeg = AllowsNegativeInt(tb);
        string text = tb.Text ?? "";
        if (IsAllowedCandidate(text, mode, allowNeg))
        {
            if (IsValidFinalValueWithoutMutation(text, mode, GetMin(tb), GetMax(tb), GetAllowEmpty(tb)))
                SetBorderValid(tb, true);
            return;
        }

        string sanitized = SanitizeText(text, mode, allowNeg);
        if (sanitized == text)
            return;

        if (!_sanitizingBoxes.Add(tb))
            return;
        try
        {
            int rawCaret = Math.Clamp(tb.CaretIndex, 0, text.Length);
            int adjustedCaret = SanitizeText(text[..rawCaret], mode, allowNeg).Length;
            tb.Text = sanitized;
            tb.CaretIndex = Math.Clamp(adjustedCaret, 0, sanitized.Length);
        }
        finally
        {
            _sanitizingBoxes.Remove(tb);
        }
    }

    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb)
            return;

        string candidate = BuildCandidateText(tb, e.Text);
        if (!IsAllowedCandidate(candidate, GetMode(tb), AllowsNegativeInt(tb)))
            e.Handled = true;
    }

    private static void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb)
            return;

        if (!TryGetDragOrPasteText(e.DataObject, out string raw))
        {
            e.CancelCommand();
            return;
        }

        string trimmed = raw.Trim();
        string candidate = BuildCandidateText(tb, trimmed);
        if (!IsAllowedCandidate(candidate, GetMode(tb), AllowsNegativeInt(tb)))
        {
            e.CancelCommand();
            return;
        }

        if (!string.Equals(raw, trimmed, StringComparison.Ordinal))
            e.DataObject = new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, trimmed);
    }

    private static void OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb)
            return;

        bool valid = NormalizeAndValidate(tb);
        SetBorderValid(tb, valid);
    }

    internal static bool NormalizeAndValidate(System.Windows.Controls.TextBox tb)
    {
        var mode = GetMode(tb);
        double min = GetMin(tb);
        double max = GetMax(tb);
        bool allowEmpty = GetAllowEmpty(tb);
        string raw = (tb.Text ?? "").Trim();

        switch (mode)
        {
            case InputConstraintMode.Int:
                if (string.IsNullOrEmpty(raw) || raw == "-")
                {
                    if (allowEmpty)
                    {
                        tb.Text = "";
                        return true;
                    }
                    if (double.IsFinite(min))
                    {
                        tb.Text = ((int)Math.Round(Math.Clamp(min, int.MinValue, int.MaxValue))).ToString(CultureInfo.InvariantCulture);
                        return true;
                    }
                    if (raw == "-")
                        tb.Text = "";
                    return false;
                }
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longVal))
                {
                    long lo = double.IsFinite(min) ? (long)Math.Round(Math.Clamp(min, int.MinValue, int.MaxValue)) : int.MinValue;
                    long hi = double.IsFinite(max) ? (long)Math.Round(Math.Clamp(max, int.MinValue, int.MaxValue)) : int.MaxValue;
                    if (hi < lo) hi = lo;
                    int clamped = (int)Math.Clamp(longVal, lo, hi);
                    string formatted = clamped.ToString(CultureInfo.InvariantCulture);
                    if (tb.Text != formatted)
                        tb.Text = formatted;
                    return true;
                }
                if (decimal.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal decVal))
                {
                    decimal lo = double.IsFinite(min) ? (decimal)Math.Round(Math.Clamp(min, int.MinValue, int.MaxValue)) : int.MinValue;
                    decimal hi = double.IsFinite(max) ? (decimal)Math.Round(Math.Clamp(max, int.MinValue, int.MaxValue)) : int.MaxValue;
                    if (hi < lo) hi = lo;
                    int clamped = (int)Math.Clamp(decVal, lo, hi);
                    string formatted = clamped.ToString(CultureInfo.InvariantCulture);
                    if (tb.Text != formatted)
                        tb.Text = formatted;
                    return true;
                }
                return false;

            case InputConstraintMode.UDecimal:
            case InputConstraintMode.Decimal:
                if (string.IsNullOrEmpty(raw) || raw is "-" or "." or "," or "-." or "-,")
                {
                    if (allowEmpty)
                    {
                        tb.Text = "";
                        return true;
                    }
                    if (double.IsFinite(min))
                    {
                        tb.Text = min.ToString("0.########", CultureInfo.InvariantCulture);
                        return true;
                    }
                    return false;
                }
                string normalized = raw.Replace(',', '.');
                if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double dblVal) &&
                    double.IsFinite(dblVal))
                {
                    double clamped = dblVal;
                    bool wasClamped = false;
                    if (double.IsFinite(min) && clamped < min)
                    {
                        clamped = min;
                        wasClamped = true;
                    }
                    if (double.IsFinite(max) && clamped > max)
                    {
                        clamped = max;
                        wasClamped = true;
                    }
                    if (wasClamped)
                        tb.Text = clamped.ToString("0.########", CultureInfo.InvariantCulture);
                    else if (raw.Contains(',') || tb.Text != raw)
                        tb.Text = normalized;
                    return true;
                }
                return false;

            case InputConstraintMode.HexColor:
                if (string.IsNullOrEmpty(raw))
                    return allowEmpty;
                string hex = raw.StartsWith('#') ? raw.ToUpperInvariant() : "#" + raw.ToUpperInvariant();
                if (hex.Length <= 7 && tb.Text != hex)
                    tb.Text = hex;
                return hex.Length == 7 && hex[0] == '#' && hex.Skip(1).All(IsHexDigit);

            case InputConstraintMode.Url:
                if (tb.Text != raw)
                    tb.Text = raw;
                if (string.IsNullOrEmpty(raw))
                    return allowEmpty;
                return Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

            case InputConstraintMode.NoWhitespace:
                if (tb.Text != raw)
                    tb.Text = raw;
                return allowEmpty || !string.IsNullOrEmpty(raw);

            default:
                return true;
        }
    }

    private static bool IsValidFinalValueWithoutMutation(string raw, InputConstraintMode mode, double min, double max, bool allowEmpty)
    {
        string trimmed = raw.Trim();
        switch (mode)
        {
            case InputConstraintMode.Int:
                if (string.IsNullOrEmpty(trimmed) || trimmed == "-")
                    return allowEmpty;
                return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv)
                    && (!double.IsFinite(min) || iv >= (long)Math.Round(Math.Clamp(min, int.MinValue, int.MaxValue)))
                    && (!double.IsFinite(max) || iv <= (long)Math.Round(Math.Clamp(max, int.MinValue, int.MaxValue)));

            case InputConstraintMode.UDecimal:
            case InputConstraintMode.Decimal:
                if (string.IsNullOrEmpty(trimmed) || trimmed is "-" or "." or "," or "-." or "-,")
                    return allowEmpty;
                return double.TryParse(trimmed.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)
                    && double.IsFinite(dv)
                    && (!double.IsFinite(min) || dv >= min)
                    && (!double.IsFinite(max) || dv <= max);

            case InputConstraintMode.HexColor:
                if (string.IsNullOrEmpty(trimmed))
                    return allowEmpty;
                string hex = trimmed.StartsWith('#') ? trimmed : "#" + trimmed;
                return hex.Length == 7 && hex[1..].All(IsHexDigit);

            case InputConstraintMode.Url:
                if (string.IsNullOrEmpty(trimmed))
                    return allowEmpty;
                return Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

            case InputConstraintMode.NoWhitespace:
                return allowEmpty || !string.IsNullOrEmpty(trimmed);

            default:
                return true;
        }
    }

    private static void SetBorderValid(System.Windows.Controls.TextBox tb, bool valid) =>
        tb.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, valid ? "HudBorderBrush" : "HudDangerBrush");

    private static string BuildCandidateText(System.Windows.Controls.TextBox tb, string incoming)
    {
        string current = tb.Text ?? "";
        int start = Math.Clamp(tb.SelectionStart, 0, current.Length);
        int length = Math.Clamp(tb.SelectionLength, 0, current.Length - start);
        return current.Remove(start, length).Insert(start, incoming);
    }

    private static bool IsAllowedCandidate(string candidate, InputConstraintMode mode, bool allowNegative = false)
    {
        if (string.IsNullOrEmpty(candidate))
            return true;

        switch (mode)
        {
            case InputConstraintMode.Int:
                for (int i = 0; i < candidate.Length; i++)
                {
                    char c = candidate[i];
                    if (c == '-' && i == 0 && allowNegative) continue;
                    if (c is >= '0' and <= '9') continue;
                    return false;
                }
                return true;

            case InputConstraintMode.UDecimal:
            {
                int sep = 0;
                foreach (char c in candidate)
                {
                    if (c is >= '0' and <= '9') continue;
                    if ((c == '.' || c == ',') && ++sep <= 1) continue;
                    return false;
                }
                return true;
            }

            case InputConstraintMode.Decimal:
            {
                int sep = 0;
                for (int i = 0; i < candidate.Length; i++)
                {
                    char c = candidate[i];
                    if (c == '-' && i == 0) continue;
                    if (c is >= '0' and <= '9') continue;
                    if ((c == '.' || c == ',') && ++sep <= 1) continue;
                    return false;
                }
                return true;
            }

            case InputConstraintMode.HexColor:
            {
                int start = candidate[0] == '#' ? 1 : 0;
                int digits = candidate.Length - start;
                if (digits > 6) return false;
                for (int i = start; i < candidate.Length; i++)
                {
                    if (!IsHexDigit(candidate[i]))
                        return false;
                }
                return true;
            }

            case InputConstraintMode.Url:
            case InputConstraintMode.NoWhitespace:
                return candidate.All(static c => !char.IsWhiteSpace(c));

            default:
                return true;
        }
    }

    private static string SanitizeText(string text, InputConstraintMode mode, bool allowNegative = false)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var chars = new System.Text.StringBuilder(text.Length);
        switch (mode)
        {
            case InputConstraintMode.Int:
                foreach (char c in text)
                {
                    if (c == '-' && allowNegative && chars.Length == 0) chars.Append(c);
                    else if (c is >= '0' and <= '9') chars.Append(c);
                }
                return chars.ToString();

            case InputConstraintMode.UDecimal:
            {
                bool hasSep = false;
                foreach (char c in text)
                {
                    if (c is >= '0' and <= '9') chars.Append(c);
                    else if ((c == '.' || c == ',') && !hasSep) { hasSep = true; chars.Append(c); }
                }
                return chars.ToString();
            }

            case InputConstraintMode.Decimal:
            {
                bool hasSep = false;
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == '-' && chars.Length == 0) chars.Append(c);
                    else if (c is >= '0' and <= '9') chars.Append(c);
                    else if ((c == '.' || c == ',') && !hasSep) { hasSep = true; chars.Append(c); }
                }
                return chars.ToString();
            }

            case InputConstraintMode.HexColor:
            {
                int hexCount = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == '#' && chars.Length == 0) chars.Append(c);
                    else if (IsHexDigit(c) && hexCount < 6) { hexCount++; chars.Append(c); }
                }
                return chars.ToString();
            }

            case InputConstraintMode.Url:
            case InputConstraintMode.NoWhitespace:
                foreach (char c in text)
                    if (!char.IsWhiteSpace(c)) chars.Append(c);
                return chars.ToString();

            default:
                return text;
        }
    }

    private static bool IsHexDigit(char c) =>
        c is (>= '0' and <= '9') or (>= 'A' and <= 'F') or (>= 'a' and <= 'f');
}
