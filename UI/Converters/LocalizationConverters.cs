// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/Converters/LocalizationConverters.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WPF IValueConverter implementations binding DataGrid columns to Core localization catalogs.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Windows.Data;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.UI.Converters;

internal sealed class MaterialValueConverter(string language, bool isCategory) : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var text = MaterialTranslations.ForLanguage(language);
        if (isCategory)
        {
            string category = value as string ?? "";
            string? key = category switch
            {
                "En bruto" => "raw",
                "Manufacturados" => "manufactured",
                "Datos codificados" => "encoded",
                _ => null
            };
            return key is null ? category : text[key];
        }

        string rarity = value switch
        {
            1 => "veryCommon",
            2 => "common",
            3 => "standard",
            4 => "rare",
            5 => "veryRare",
            _ => "unclassified"
        };
        return text[rarity];
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal sealed class OperationsValueConverter(string language, OperationsValue kind) : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (kind, value) switch
    {
        (OperationsValue.CargoState, CargoItem cargo) => OperationsTranslations.CargoState(cargo, language),
        (OperationsValue.MissionName, MissionItem mission) => OperationsTranslations.MissionName(mission, language),
        (OperationsValue.MissionExpiry, MissionItem mission) => OperationsTranslations.Expiry(mission.Expiry, language),
        (OperationsValue.MissionRemaining, MissionItem mission) => OperationsTranslations.Remaining(mission.Expiry, language),
        (OperationsValue.PassengerType, PassengerItem passenger) => OperationsTranslations.PassengerType(passenger, language),
        (OperationsValue.PassengerCount, PassengerItem passenger) => passenger.Count?.ToString("N0", CultureInfo.GetCultureInfo(LanguageCatalog.ResolveOrDefault(language))) ?? "—",
        (OperationsValue.PassengerExpiry, PassengerItem passenger) => OperationsTranslations.Expiry(passenger.Expiry, language),
        (OperationsValue.BackpackType, BackpackItem item) => OperationsTranslations.BackpackType(item, language),
        (OperationsValue.MarketFlags, MarketCommodityItem item) => OperationsTranslations.MarketFlags(item, language),
        _ => throw new InvalidOperationException($"Invalid operations value kind: {kind}.")
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
