using System.Globalization;

namespace BeeMemoryBank.Phone.Shared.Localization;

/// <summary>
/// The interface strings of the app, in the language of the phone. Each app keeps its own text in
/// <c>Resources/Strings/AppResources.resx</c> (the default, English) and <c>AppResources.ru.resx</c>
/// and hands its resource manager over in <see cref="IPhoneLook.Strings"/>; the manager picks the
/// satellite assembly by <see cref="CultureInfo.CurrentUICulture"/>, which the phone sets from its
/// language.
/// </summary>
public static class AppStrings
{
    /// <summary>The string for <paramref name="key"/> in the phone's language; the key itself when it is missing (never a blank screen).</summary>
    public static string Get(string key)
        => PhoneLook.Current.Strings.GetString(key, CultureInfo.CurrentUICulture) ?? key;

    /// <summary>The same, with placeholders filled (<c>{0}</c>, <c>{1}</c> ...).</summary>
    public static string Format(string key, params object[] args)
        => string.Format(CultureInfo.CurrentUICulture, Get(key), args);
}
