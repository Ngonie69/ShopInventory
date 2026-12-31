using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ShopInventory.Configuration;

namespace ShopInventory.Services;

/// <summary>
/// Which lock, if any, a failed sign-in just switched on.
/// </summary>
public enum SignInLockout
{
    None,

    /// <summary>The account name, from this address only.</summary>
    Account,

    /// <summary>Every account name from this address.</summary>
    Address
}

/// <summary>
/// Counts failed password sign-ins and says when there have been too many.
/// </summary>
/// <remarks>
/// Two counts are kept, because one address is rarely one person. Every till in a shop reaches the
/// platform from the shop's one public address, and until 2026-12-02 the count was kept per address
/// alone: five mistyped passwords locked every account in the shop, and signing in as somebody else,
/// from any till, still answered "Too many failed login attempts" for the next fifteen minutes.
/// <list type="bullet">
/// <item>Per account name from an address. <see cref="SecuritySettings.MaxFailedLoginAttempts"/>
/// failures lock that name from that address; another account at the same shop still signs in. The
/// account itself is locked everywhere by <see cref="AuthService"/>'s own count on the user row.</item>
/// <item>Per address, across every name. <see cref="SecuritySettings.MaxFailedLoginAttemptsPerIpAddress"/>
/// failures lock the address. This is the guard against one source working through many accounts,
/// so it sits well above what a busy shop's honest mistakes reach.</item>
/// </list>
/// Each count covers <see cref="SecuritySettings.LockoutDurationMinutes"/> from its first failure, and
/// a failure after that starts it again. Before, a count was kept until a successful sign-in from the
/// address, so a few typos spread over a week added up to a lockout.
/// <para>
/// In memory and one for the process (a singleton, where the services that use it are scoped): a restart
/// clears every count. Private, loopback and unreadable addresses are never counted, because behind a
/// proxy that does not forward the client's address they would put every caller in one count.
/// </para>
/// </remarks>
public sealed class SignInThrottle(TimeProvider? clock = null)
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private long _nextSweepTicks;

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Whether a sign-in as <paramref name="username"/> from <paramref name="ipAddress"/> is refused
    /// without checking the password.
    /// </summary>
    public bool IsLockedOut(string? ipAddress, string? username)
    {
        if (!TryGetTrackedAddress(ipAddress, out var address))
        {
            return false;
        }

        var now = Now;
        return IsLocked(address, now) || IsLocked(AccountKey(address, username), now);
    }

    /// <summary>
    /// Counts one failed sign-in, and says which lock it switched on.
    /// </summary>
    public SignInLockout RecordFailure(string? ipAddress, string? username, SecuritySettings settings)
    {
        if (!TryGetTrackedAddress(ipAddress, out var address))
        {
            return SignInLockout.None;
        }

        var now = Now;
        var window = TimeSpan.FromMinutes(Math.Max(1, settings.LockoutDurationMinutes));
        SweepIfDue(now, window);

        var accountLocked = Count(AccountKey(address, username), Math.Max(1, settings.MaxFailedLoginAttempts), now, window);
        var addressLocked = Count(address, Math.Max(1, settings.MaxFailedLoginAttemptsPerIpAddress), now, window);

        return addressLocked ? SignInLockout.Address
            : accountLocked ? SignInLockout.Account
            : SignInLockout.None;
    }

    /// <summary>
    /// Forgets the failures for <paramref name="username"/> from <paramref name="ipAddress"/>, after it
    /// signs in.
    /// </summary>
    /// <remarks>
    /// The address's own count is left to run out. Clearing it here would let anyone holding one
    /// working account reset it between guesses at the others.
    /// </remarks>
    public void Clear(string? ipAddress, string? username)
    {
        if (TryGetTrackedAddress(ipAddress, out var address))
        {
            _windows.TryRemove(AccountKey(address, username), out _);
        }
    }

    /// <summary>
    /// Forgets the failures for an account from every address, when its lockout is lifted: an
    /// administrator unlocked it, or its password was replaced.
    /// </summary>
    /// <remarks>
    /// Without this, somebody unlocked by an administrator went on being refused from the address they
    /// had failed at until this count ran out. Each address's own count is left alone, as in
    /// <see cref="Clear"/>. Only this process's counts are reached.
    /// </remarks>
    /// <param name="names">Every name the account signs in with: its username and its email.</param>
    public void ClearAccount(params string?[] names)
    {
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var suffix = AccountKey(string.Empty, name);
            foreach (var key in _windows.Keys)
            {
                // From the first "|", which is where the address ends, so a name with one of its own
                // is compared whole.
                var separator = key.IndexOf('|');
                if (separator >= 0 && string.Equals(key[separator..], suffix, StringComparison.Ordinal))
                {
                    _windows.TryRemove(key, out _);
                }
            }
        }
    }

    private bool IsLocked(string key, DateTime now)
    {
        if (!_windows.TryGetValue(key, out var window))
        {
            return false;
        }

        lock (window)
        {
            return window.LockedUntilUtc is { } until && until > now;
        }
    }

    /// <returns>True when this failure is the one that locked <paramref name="key"/>.</returns>
    private bool Count(string key, int limit, DateTime now, TimeSpan length)
    {
        var window = _windows.GetOrAdd(key, static _ => new Window());

        lock (window)
        {
            if (window.LockedUntilUtc is { } until && until > now)
            {
                return false;
            }

            // A window that has run out, or a lock that has, starts the count again. A lock that had
            // expired used to keep its count, so the next single failure locked the address again.
            if (window.Failures == 0 || window.LockedUntilUtc is not null || now - window.StartedUtc >= length)
            {
                window.StartedUtc = now;
                window.Failures = 0;
                window.LockedUntilUtc = null;
            }

            window.Failures++;
            if (window.Failures < limit)
            {
                return false;
            }

            window.LockedUntilUtc = now + length;
            return true;
        }
    }

    /// <summary>
    /// Drops counts that can no longer lock anything, so trying many names cannot grow the table
    /// without bound.
    /// </summary>
    private void SweepIfDue(DateTime now, TimeSpan length)
    {
        var due = Interlocked.Read(ref _nextSweepTicks);
        if (now.Ticks < due ||
            Interlocked.CompareExchange(ref _nextSweepTicks, (now + SweepInterval).Ticks, due) != due)
        {
            return;
        }

        foreach (var entry in _windows)
        {
            bool spent;
            lock (entry.Value)
            {
                spent = entry.Value.LockedUntilUtc is { } until
                    ? until <= now
                    : now - entry.Value.StartedUtc >= length;
            }

            if (spent)
            {
                _windows.TryRemove(entry);
            }
        }
    }

    // Lower-cased and trimmed because the platform matches the name that way; "|" cannot appear in
    // an address, so the two kinds of key never collide.
    private static string AccountKey(string address, string? username) =>
        $"{address}|{(username ?? string.Empty).Trim().ToLowerInvariant()}";

    private static bool TryGetTrackedAddress(string? ipAddress, out string address)
    {
        address = string.Empty;

        if (string.IsNullOrWhiteSpace(ipAddress) || !IPAddress.TryParse(ipAddress, out var parsed))
        {
            return false;
        }

        parsed = Normalize(parsed);
        if (IsInternalOrReserved(parsed))
        {
            return false;
        }

        address = parsed.ToString();
        return true;
    }

    /// <summary>
    /// An IPv4 address reached over IPv6 (<c>::ffff:a.b.c.d</c>) is counted as the IPv4 address.
    /// </summary>
    private static IPAddress Normalize(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        var bytes = address.GetAddressBytes();
        var hasEmbeddedIpv4 = bytes.Take(12).All(static value => value == 0) ||
                              (bytes.Take(10).All(static value => value == 0) && bytes[10] == 0xFF && bytes[11] == 0xFF);

        return hasEmbeddedIpv4 ? new IPAddress(bytes[^4..]) : address;
    }

    private static bool IsInternalOrReserved(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.None) || address.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] switch
            {
                0 => true,
                10 => true,
                127 => true,
                169 when bytes[1] == 254 => true,
                172 when bytes[1] >= 16 && bytes[1] <= 31 => true,
                192 when bytes[1] == 168 => true,
                _ => false
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return address.IsIPv6LinkLocal ||
                   address.IsIPv6SiteLocal ||
                   address.IsIPv6Multicast ||
                   address.Equals(IPAddress.IPv6Loopback) ||
                   (bytes[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    private sealed class Window
    {
        public DateTime StartedUtc;
        public int Failures;
        public DateTime? LockedUntilUtc;
    }
}
