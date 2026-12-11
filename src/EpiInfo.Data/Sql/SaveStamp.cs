using System.Security.Principal;

namespace EpiInfo.Data.Sql;

/// <summary>
/// The logon name and time a write records in the base table's save-stamp columns
/// (<c>FirstSaveLogonName</c>, <c>FirstSaveTime</c>, <c>LastSaveLogonName</c>, <c>LastSaveTime</c>).
/// </summary>
/// <remarks>
/// <para>
/// This type is the only place a stamp is computed. The logon name is the identity of the API process,
/// never a value from configuration, a request header or the caller, because callers cannot supply stamps.
/// </para>
/// <para>
/// A write takes one stamp from <see cref="Now"/> and uses it for every stamp column it writes, so a create
/// stores equal first-save and last-save values. Each stamp column is written only when that column exists
/// in the base table, independently of the others; the writer decides this from the resolved form schema.
/// Stamp values are bound as parameters and never written to a log.
/// </para>
/// </remarks>
/// <param name="LogonName">The logon name of the API process; see <see cref="CurrentLogonName"/>.</param>
/// <param name="Time">The server's local time, truncated to whole seconds.</param>
internal readonly record struct SaveStamp(string LogonName, DateTime Time)
{
    /// <summary>
    /// Takes the stamp for one write: the current logon name and the server's local
    /// <see cref="DateTime.Now"/> truncated to whole seconds.
    /// </summary>
    internal static SaveStamp Now() => new(CurrentLogonName(), TruncateToSecond(DateTime.Now));

    /// <summary>
    /// The logon name of the API process: <see cref="WindowsIdentity.Name"/> (<c>DOMAIN\user</c>) on Windows,
    /// as legacy Epi Info writes it, and <see cref="Environment.UserName"/> on every other platform.
    /// </summary>
    internal static string CurrentLogonName()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }

        return Environment.UserName;
    }

    /// <summary>
    /// Drops the sub-second part of <paramref name="value"/> and keeps its <see cref="DateTime.Kind"/>.
    /// </summary>
    /// <remarks>
    /// Legacy binds <c>DateTime.Now.ToString()</c>, whose text has no fraction, so its stamps are whole
    /// seconds. Truncating here keeps that precision, and a <c>datetime</c> column stores the value exactly.
    /// </remarks>
    internal static DateTime TruncateToSecond(DateTime value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, value.Kind);
}
