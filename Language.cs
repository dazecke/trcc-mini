using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

internal enum LanguageMode : byte { Automatic, German, English }

// The UI language is a per-user setting independent of media and profiles.
internal static class AppLanguage
{
    internal static readonly LanguageMode Mode = Read();
    internal static readonly bool German = Mode == LanguageMode.German ||
        (Mode == LanguageMode.Automatic && (GetUserDefaultUILanguage() & 0x03ff) == 0x07);

    internal static void ApplyDialogLanguage()
    {
        string culture = German ? "de-DE" : "en-US";
        Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        uint count;
        SetThreadPreferredUILanguages(8, culture + "\0\0", out count);
    }

    private static LanguageMode Read()
    {
        try
        {
            using (var file = File.OpenRead(Path.Combine(ImageSelection.Folder, "language.bin")))
            {
                if (file.Length == 1)
                {
                    int value = file.ReadByte();
                    if (value >= 0 && value <= (int)LanguageMode.English) return (LanguageMode)value;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return LanguageMode.Automatic;
    }

    internal static void Save(LanguageMode value)
    {
        ImageSelection.WriteAtomically(Path.Combine(ImageSelection.Folder, "language.bin"),
            writer => writer.Write((byte)value));
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetThreadPreferredUILanguages(uint flags, string languages, out uint count);
}

internal static partial class L
{
    private static string Select(string german, string english) { return AppLanguage.German ? german : english; }
    internal static readonly string Language = Select("Sprache", "Language");
    internal static readonly string Automatic = Select("Automatisch", "Automatic");
    internal const string GermanLanguage = "Deutsch", EnglishLanguage = "English";
    internal static readonly string RestartForLanguage = Select("Sprache gespeichert. TRCC Mini neu starten.", "Language saved. Restart TRCC Mini.");
    internal static readonly string CouldNotSaveLanguage = Select("Sprache konnte nicht gespeichert werden. ", "Could not save the language. ");
    internal static readonly string ConfirmOverwriteProfile = Select("Profil „{0}“ überschreiben?", "Overwrite profile “{0}”?");
    internal static readonly string ConfirmSwitchProfile = Select("Änderungen an „{0}“ vor dem Wechsel zu „{1}“ speichern?",
        "Save changes to “{0}” before switching to “{1}”?");
    internal static readonly string ConfirmReloadProfile = Select("Ungespeicherte Änderungen an „{0}“ verwerfen und das Profil erneut laden?",
        "Discard unsaved changes to “{0}” and reload the profile?");
    internal static readonly string ConfirmDeleteProfile = Select("Profil „{0}“ löschen?", "Delete profile “{0}”?");
}
