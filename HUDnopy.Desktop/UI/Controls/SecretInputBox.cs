// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/SecretInputBox.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Masked PasswordBox wrapper with reveal toggle and Text API parity.
// -----------------------------------------------------------------------------

using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace HUDnopy;

/// <summary>
/// Masked secret input control exposing a <see cref="Text"/> property backed by a
/// <see cref="PasswordBox"/> and an optional reveal toggle button.
/// </summary>
public sealed class SecretInputBox : Grid
{
    private readonly PasswordBox _passwordBox;
    private readonly System.Windows.Controls.TextBox _textBox;
    private readonly System.Windows.Controls.Button _toggleButton;
    private string _text = "";
    private bool _syncing;
    private bool _isRevealed;
    private int _maxLength;
    private InputConstraintMode _constraintMode = InputConstraintMode.None;

    public SecretInputBox()
    {
        MinHeight = 38;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _passwordBox = new PasswordBox
        {
            MinHeight = 38,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4)
        };
        _passwordBox.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "HudBgBrush");
        _passwordBox.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudTextBrush");
        _passwordBox.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "HudBorderBrush");
        _passwordBox.PasswordChanged += OnPasswordBoxChanged;
        SetColumn(_passwordBox, 0);
        Children.Add(_passwordBox);

        _textBox = new System.Windows.Controls.TextBox
        {
            MinHeight = 38,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4),
            Visibility = Visibility.Collapsed
        };
        _textBox.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "HudBgBrush");
        _textBox.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudTextBrush");
        _textBox.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "HudBorderBrush");
        _textBox.TextChanged += OnTextBoxChanged;
        SetColumn(_textBox, 0);
        Children.Add(_textBox);

        _toggleButton = new System.Windows.Controls.Button
        {
            Content = "👁",
            MinWidth = 38,
            MinHeight = 38,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(6, 4, 6, 4),
            ToolTip = "Show / Hide"
        };
        _toggleButton.SetResourceReference(StyleProperty, "HudIconButtonStyle");
        AutomationProperties.SetName(_toggleButton, "Toggle secret visibility");
        _toggleButton.Click += (_, _) => IsRevealed = !IsRevealed;
        SetColumn(_toggleButton, 1);
        Children.Add(_toggleButton);

        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && _isRevealed)
                IsRevealed = false;
        };
        Unloaded += (_, _) =>
        {
            if (_isRevealed)
                IsRevealed = false;
        };
    }

    public string Text
    {
        get => _text;
        set => SetText(value ?? "");
    }

    public int MaxLength
    {
        get => _maxLength;
        set
        {
            _maxLength = value;
            _passwordBox.MaxLength = value;
            _textBox.MaxLength = value;
        }
    }

    public bool IsRevealed
    {
        get => _isRevealed;
        set
        {
            if (_isRevealed == value)
                return;
            _isRevealed = value;
            _syncing = true;
            try
            {
                if (_isRevealed)
                {
                    _textBox.Text = _text;
                    string coerced = _textBox.Text ?? "";
                    if (!string.Equals(_text, coerced, StringComparison.Ordinal))
                        _text = coerced;
                    _passwordBox.Visibility = Visibility.Collapsed;
                    _textBox.Visibility = Visibility.Visible;
                    _toggleButton.Content = "🙈";
                    _textBox.Focus();
                    _textBox.CaretIndex = coerced.Length;
                }
                else
                {
                    _passwordBox.Password = _text;
                    ClearHiddenTextBox();
                    _textBox.Visibility = Visibility.Collapsed;
                    _passwordBox.Visibility = Visibility.Visible;
                    _toggleButton.Content = "👁";
                    _passwordBox.Focus();
                }
            }
            finally
            {
                _syncing = false;
            }
        }
    }

    public InputConstraintMode ConstraintMode
    {
        get => _constraintMode;
        set
        {
            _constraintMode = value;
            InputConstraint.SetMode(_textBox, value);
        }
    }

    private void SetText(string value)
    {
        if (_maxLength > 0 && value.Length > _maxLength)
            value = value[.._maxLength];
        _text = value;
        _syncing = true;
        try
        {
            if (!string.Equals(_passwordBox.Password, value, System.StringComparison.Ordinal))
                _passwordBox.Password = value;
            if (_isRevealed)
            {
                if (!string.Equals(_textBox.Text, value, System.StringComparison.Ordinal))
                    _textBox.Text = value;
                string coerced = _textBox.Text ?? "";
                if (!string.Equals(coerced, _text, System.StringComparison.Ordinal))
                {
                    _text = coerced;
                    if (!string.Equals(_passwordBox.Password, coerced, System.StringComparison.Ordinal))
                        _passwordBox.Password = coerced;
                }
            }
            else
            {
                ClearHiddenTextBox();
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ClearHiddenTextBox()
    {
        if (_textBox.Text.Length > 0)
            _textBox.Text = string.Empty;
        if (_textBox.IsUndoEnabled)
        {
            _textBox.IsUndoEnabled = false;
            _textBox.IsUndoEnabled = true;
        }
    }

    private void OnPasswordBoxChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing)
            return;
        string pwd = _passwordBox.Password ?? "";
        if (_constraintMode is InputConstraintMode.NoWhitespace or InputConstraintMode.Url && pwd.Any(char.IsWhiteSpace))
        {
            pwd = string.Concat(pwd.Where(static c => !char.IsWhiteSpace(c)));
            _syncing = true;
            try { _passwordBox.Password = pwd; }
            finally { _syncing = false; }
        }
        else if (_constraintMode == InputConstraintMode.HexColor)
        {
            string filtered = string.Concat(pwd.Where(static c => char.IsAsciiHexDigit(c) || c == '#'));
            if (filtered.Length > 7)
                filtered = filtered[..7];
            if (!string.Equals(filtered, pwd, System.StringComparison.Ordinal))
            {
                pwd = filtered;
                _syncing = true;
                try { _passwordBox.Password = pwd; }
                finally { _syncing = false; }
            }
        }
        _text = pwd;
    }

    private void OnTextBoxChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing)
            return;
        _text = _textBox.Text ?? "";
    }
}
