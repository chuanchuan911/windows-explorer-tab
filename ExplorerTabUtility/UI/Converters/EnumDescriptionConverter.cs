using System;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Globalization;
using System.ComponentModel;

namespace ExplorerTabUtility.UI.Converters;

public class EnumDescriptionConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value == null) return DependencyProperty.UnsetValue;

        var valueStr = value.ToString()!;

        // The localized dictionary wins, so the combo boxes can be translated without touching
        // the enum attributes. Key format: "{EnumTypeName}_{MemberName}", e.g. "HotKeyAction_Open".
        var localized = Managers.LocalizationManager.Get($"{value.GetType().Name}_{valueStr}");
        if (!string.Equals(localized, $"{value.GetType().Name}_{valueStr}", StringComparison.Ordinal))
            return localized;

        var fieldInfo = value.GetType().GetField(valueStr);
        if (fieldInfo == null) return valueStr;

        var descriptionAttribute = fieldInfo.GetCustomAttributes(typeof(DescriptionAttribute), false)
            .FirstOrDefault() as DescriptionAttribute;

        return descriptionAttribute?.Description ?? valueStr;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value;
    }
}