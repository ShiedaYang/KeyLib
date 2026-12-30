using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using System.Threading.Tasks;

internal static class CoreTest
{
    internal static void Run(string report)
    {
        string dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(report)), "test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        const string password = "Offline-demo-master-with-length";
        const string secret = "UniquelyIdentifiableTestSecret!8";
        string first = Path.Combine(dir, "primary.softvault");
        string second = Path.Combine(dir, "received.softvault");
        try
        {
            using (VaultSession vault = VaultSession.Open(first, password, true))
            {
                vault.Save(new VaultEntry { Id = Guid.NewGuid().ToString("N"), Name = "Sample",
                    User = "SampleLogin", Password = secret, Origin = "https://example.com" });
                Assert(!Encoding.UTF8.GetString(vault.Snapshot()).Contains(secret), "no readable password in vault");
                Assert(!Encoding.UTF8.GetString(vault.Snapshot()).Contains("SampleLogin"), "no readable username in vault");
                using (var reopen = VaultSession.Open(first, password, false))
                {
                    Assert(reopen.Entries.Single().Password == secret, "correct master can decrypt saved entry");
                    var legacy = VaultFormat.Json().Deserialize<VaultEntry>(
                        "{\"Name\":\"A legacy item\",\"User\":\"old-user\",\"Password\":\"legacy-demo\",\"Favorite\":true}");
                    Assert(legacy.Password == "legacy-demo" && legacy.User == "old-user",
                        "retired favorite field does not affect opening existing entries");
                }
                Reject(() => VaultSession.Open(first, "incorrect-password", false), "wrong master rejected");
                byte[] corrupted = vault.Snapshot();
                corrupted[corrupted.Length - 1] ^= 1;
                string invalid = Path.Combine(dir, "modified.softvault");
                VaultFormat.WriteAtomic(invalid, corrupted);
                Reject(() => VaultSession.Open(invalid, password, false), "altered vault rejected");
                File.AppendAllText(report, "PASS encrypted persistence, open, wrong password, tamper\r\n");

                foreach (bool symbols in new[] { false, true })
                foreach (int length in new[] { 12, 24, 96 })
                {
                    string[] generated = Enumerable.Range(0, 40).Select(_ => Passwords.Generate(length, symbols)).ToArray();
                    Assert(generated.Distinct().Count() == 40, "fresh random samples");
                    Assert(generated.All(item => item.Length == length && item.Any(char.IsUpper) && item.Any(char.IsLower)
                        && item.Any(char.IsDigit) && (symbols ? item.Any(c => !char.IsLetterOrDigit(c)) : item.All(char.IsLetterOrDigit))),
                        "generated policy");
                    Assert(generated.All(item => item.All(c => c >= '!' && c <= '~' && !char.IsWhiteSpace(c))),
                        "generated passwords contain only printable characters without whitespace");
                }
                File.AppendAllText(report, "PASS password generator\r\n");
                VerifySecuritySettings(dir);
                File.AppendAllText(report, "PASS idle lock settings, master password rotation, failure rollback and old backups\r\n");
                VerifyHotkeys(dir);
                File.AppendAllText(report, "PASS single-key and multi-key shortcuts, persistence and invalid settings fallback\r\n");
                VerifyFillModes();
                File.AppendAllText(report, "PASS quick fill modes and empty username protection\r\n");
                VerifyInputDiscovery();
                File.AppendAllText(report, "PASS cold field discovery, cancellation and input-anchored popup geometry\r\n");
                VerifyBrowserBinding();
                VerifyLegacyBrowserCleanup(dir, first);
                File.AppendAllText(report, "PASS native browser document binding and obsolete browser settings cleanup\r\n");
                VerifyIdentityReuse(dir);
                File.AppendAllText(report, "PASS executable digest reuse, replacement detection and encrypted note associations across restart\r\n");
                VerifyApplicationUpdate(dir);
                File.AppendAllText(report, "PASS application verification update preserves accounts, scope and encrypted persistence\r\n");

                VerifyTransfer(dir, vault.Snapshot(), second).GetAwaiter().GetResult();
                using (var imported = VaultSession.Open(second, password, false))
                {
                    Assert(imported.Entries.Single().Password == secret, "received backup restores");
                    Assert(vault.Merge(imported.Entries) == 0, "merge avoids duplicates");
                    using (var recipient = VaultSession.Open(Path.Combine(dir, "merged.softvault"), "Recipient master passphrase", true))
                    {
                        var repeated = imported.Entries.Concat(imported.Entries).ToList();
                        byte[] before = recipient.Snapshot();
                        Assert(recipient.CountNew(repeated) == 1 && recipient.Entries.Count == 0 &&
                            before.SequenceEqual(recipient.Snapshot()), "preview skips repeated entries without writing the vault");
                        Assert(recipient.Merge(repeated) == 1 && recipient.CountNew(repeated) == 0,
                            "preview and import agree, backup is re-encrypted with recipient master");
                        Assert(recipient.Entries[0].Password == secret, "merged entry intact");
                    }
                }
                File.AppendAllText(report, "PASS LAN discovery, dual approval, rejection, encrypted receipt, import preview and merge\r\n");
            }
            Assert(VaultFormat.WebOrigin("https://EXAMPLE.com:8443/path?q=1") == "https://example.com:8443", "origin scope");
            Assert(VaultFormat.WebOrigin("http://example.com").Length == 0, "non-HTTPS rejected");
            File.AppendAllText(report, "PASS browser origin validation\r\nPASS core suite\r\n");
        }
        catch (Exception error) { File.AppendAllText(report, "FAIL " + error + "\r\n"); }
        finally
        {
            foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
            Directory.Delete(dir);
        }
    }

    private static async Task VerifyTransfer(string directory, byte[] snapshot, string output)
    {
        string folder = BackupLocation.ChooseFolder(directory, directory);
        Assert(folder == Path.Combine(directory, "Data", "Backups"), "install-relative default backup directory");
        string example = BackupLocation.Suggest(folder);
        File.WriteAllBytes(example, snapshot);
        Assert(example != BackupLocation.Suggest(folder), "backup names do not overwrite previous files");
        string alternative = BackupLocation.ChooseFolder(example, directory);
        Assert(alternative == Path.Combine(directory, "KeyLib", "Backups"), "unwritable install falls back to local application data");
        Directory.Delete(alternative);
        Directory.Delete(Path.GetDirectoryName(alternative));
        File.Delete(example);
        Directory.Delete(folder);
        Directory.Delete(Path.GetDirectoryName(folder));

        using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(12)))
        {
            var lan = new LanDiscovery(true);
            var token = timeout.Token;
            var allow = new TaskCompletionSource<bool>();
            var asked = new TaskCompletionSource<string>();
            var receive = Transfer.Receive(lan, output, request =>
            {
                asked.TrySetResult(request.Check);
                return allow.Task;
            }, token);
            var devices = await lan.Find(token);
            Assert(devices.Length == 1 && devices[0].Name == Environment.MachineName, "find the waiting KeyLib receiver");
            string shown = null;
            var send = Transfer.Send(lan, devices[0], snapshot, request =>
            {
                shown = request.Check;
                return Task.FromResult(true);
            }, token);
            if (await Task.WhenAny(asked.Task, send, receive, Task.Delay(7000)) != asked.Task)
            {
                if (send.IsFaulted) await send;
                if (receive.IsFaulted) await receive;
                throw new Exception("receiver authorization missing");
            }
            Assert(!File.Exists(output) && !send.IsCompleted, "no file before approval");
            allow.SetResult(true);
            await Task.WhenAll(receive, send);
            Assert(shown != null && shown.Length == 6 && shown == asked.Task.Result, "matching human verification numbers");
            Assert(snapshot.SequenceEqual(File.ReadAllBytes(output)), "confirmed snapshot matches");

            string blocked = Path.Combine(directory, "declined.softvault");
            var denied = Transfer.Receive(lan, blocked, request => Task.FromResult(false), token);
            var target = (await lan.Find(token)).Single();
            var declined = Transfer.Send(lan, target, snapshot, request => Task.FromResult(true), token);
            try { await Task.WhenAll(denied, declined); } catch (Exception) { }
            Assert(!File.Exists(blocked) && denied.IsCanceled && declined.Status != TaskStatus.RanToCompletion,
                "decline prevents transmission");

            // A changed discovery key must not be silently replaced during the handshake.
            bool prompted = false;
            var listening = Transfer.Receive(lan, blocked, request => { prompted = true; return Task.FromResult(true); }, token);
            var substituted = (await lan.Find(token)).Single();
            substituted.PublicKey[0] ^= 1;
            var invalid = Transfer.Send(lan, substituted, snapshot, request => { prompted = true; return Task.FromResult(true); }, token);
            try { await Task.WhenAll(listening, invalid); } catch (Exception) { }
            Assert(!prompted && !File.Exists(blocked) && invalid.IsFaulted && listening.IsFaulted,
                "wrong public key rejected before approval");
        }
    }

    private static void VerifySecuritySettings(string dir)
    {
        var idle = new IdleLockSetting(dir);
        Assert(idle.Enabled && idle.Minutes == 5 && !idle.Expired(299999) && idle.Expired(300000), "default lock threshold");
        string idlePath = Path.Combine(dir, "idle-minutes.txt");
        File.WriteAllText(idlePath, "15");
        idle = new IdleLockSetting(dir);
        Assert(idle.Enabled && idle.Minutes == 15, "legacy idle settings");
        foreach (int minutes in new[] { 1, 7, 43, 1440, IdleLockSetting.MaxMinutes })
        {
            idle.Set(minutes, true);
            var saved = new IdleLockSetting(dir);
            uint threshold = (uint)minutes * 60000;
            Assert(saved.Minutes == minutes && !saved.Expired(threshold - 1) && saved.Expired(threshold),
                "saved lock threshold");
            saved.Set(minutes, false);
            idle = new IdleLockSetting(dir);
            Assert(!idle.Enabled && idle.Minutes == minutes && !idle.Expired(uint.MaxValue), "idle lock disabled");
            idle.Set(idle.Minutes, true);
            Assert(new IdleLockSetting(dir).Expired(threshold), "idle lock re-enabled");
        }
        foreach (string invalid in new[] { "0", "-1", "1.5", "off:", "off:0", "off:wrong",
            (IdleLockSetting.MaxMinutes + 1).ToString(), "999999999999999999999" })
        {
            File.WriteAllText(idlePath, invalid);
            idle = new IdleLockSetting(dir);
            Assert(idle.Enabled && idle.Minutes == 5, "invalid lock settings fallback");
        }

        // A version-specific field must survive rotation even though VaultEntry does not map it.
        byte[] payload = Encoding.UTF8.GetBytes("[{\"Favorite\":true}]");
        byte[] oldKey = Sodium.Random(Sodium.KeyBytes), newKey = Sodium.Random(Sodium.KeyBytes);
        try
        {
            byte[] nonce = Sodium.Random(Sodium.NonceBytes);
            byte[] header = VaultFormat.Join(Encoding.ASCII.GetBytes("SVLT0001"), Sodium.Random(16), nonce);
            byte[] originalBytes = VaultFormat.Join(header, Sodium.Encrypt(payload, header, nonce, oldKey));
            byte[] rotated = VaultFormat.Reencrypt(originalBytes, oldKey, Sodium.Random(16), newKey);
            byte[] newHeader = rotated.Take(header.Length).ToArray();
            byte[] decoded = Sodium.Decrypt(rotated.Skip(header.Length).ToArray(), newHeader,
                newHeader.Skip(header.Length - Sodium.NonceBytes).ToArray(), newKey);
            Assert(decoded.SequenceEqual(payload), "rotation preserves unrecognized fields");
        }
        finally { Sodium.Clear(oldKey); Sodium.Clear(newKey); }

        const string original = "demo-OldPassword-42", next = "demo-NewPassword-43";
        string path = Path.Combine(dir, "rotate.softvault"), copy = Path.Combine(dir, "before.softvault");
        using (var session = VaultSession.Open(path, original, true))
        {
            var entry = new VaultEntry { Id = Guid.NewGuid().ToString("N"), Name = "Example", User = "demo",
                Password = "offline-example", Origin = "https://example.com", Notes = "Test" };
            session.Save(entry);
            var snapshot = session.Snapshot();
            VaultFormat.WriteAtomic(copy, snapshot);
            foreach (var pair in new[] { new[] { "wrong", next }, new[] { original, original },
                new[] { original, "short" }, new[] { original, new string('a', 257) } })
            {
                try
                {
                    session.ChangeMasterPasswordAsync(pair[0], pair[1]).GetAwaiter().GetResult();
                    throw new InvalidOperationException("invalid password change accepted");
                }
                catch (ArgumentException) { }
                Assert(snapshot.SequenceEqual(session.Snapshot()), "invalid input must not modify vault");
            }
            using (var lease = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    session.ChangeMasterPasswordAsync(original, next).GetAwaiter().GetResult();
                    throw new InvalidOperationException("replaced a locked file");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            Assert(snapshot.SequenceEqual(session.Snapshot()), "write failure preserves encrypted file");
            session.ChangeMasterPasswordAsync(original, next).GetAwaiter().GetResult();
            Assert(!VaultFormat.Salt(snapshot).SequenceEqual(VaultFormat.Salt(session.Snapshot())), "new salt");
            Reject(() => VaultSession.Open(path, original, false), "retire old password");
            using (var restored = VaultSession.Open(path, next, false))
                Assert(restored.Entries.Single().SameData(entry), "new password opens intact vault");
            entry.Name = "After";
            session.Save(entry);
            using (var restored = VaultSession.Open(path, next, false))
                Assert(restored.Entries.Single().Name == "After", "live session writes with new key");
            using (var backup = VaultSession.Open(copy, original, false))
                Assert(backup.Entries.Single().Name == "Example", "prior backup remains unchanged");
        }
    }

    private static void VerifyHotkeys(string dir)
    {
        string path = Path.Combine(dir, "hotkey.txt");
        Assert(Hotkey.Load(path).Display == "Alt+C", "default shortcut remains Alt+C");
        foreach (string text in new[] { "F8", "C", "Ctrl", "Alt+X", "Ctrl+Q", "Shift+F8", "Alt+1", "Ctrl+Alt+C",
            "Ctrl+Alt+Shift+F9", "Win+F6", "Shift+C", "Ctrl+J+K", "A+B+C+D+E+F+G", "NumPad2", "Ctrl+/" })
        {
            Hotkey value;
            Assert(Hotkey.TryParse(text, out value), "valid shortcut: " + text);
            value.Save(path);
            Assert(Hotkey.Load(path).SameAs(value) && value.Display == text, "shortcut persists: " + text);
        }
        Hotkey parsed;
        Assert(Hotkey.TryParse("shift+ctrl+Alt+f9", out parsed) && parsed.NativeBinding &&
            parsed.NativeModifiers == 0x4007 && parsed.Key == Keys.F9, "combined modifier flags");
        Assert(Hotkey.TryParse("F8", out parsed) && parsed.NativeBinding &&
            parsed.NativeModifiers == 0x4000 && parsed.Key == Keys.F8, "unmodified function key");
        Assert(Hotkey.TryParse("K+ctrl+J", out parsed) && parsed.Display == "Ctrl+J+K" &&
            !parsed.NativeBinding, "multiple ordinary keys, order independent");
        var chord = new ChordState();
        var held = new System.Collections.Generic.HashSet<Keys> { Keys.ControlKey, Keys.J };
        Assert(!chord.Pressed(parsed, held.Contains), "partial chord");
        held.Add(Keys.K);
        Assert(chord.Pressed(parsed, held.Contains) && !chord.Pressed(parsed, held.Contains), "one action per press");
        held.Remove(Keys.J);
        Assert(!chord.Pressed(parsed, held.Contains), "release resets chord");
        held.Add(Keys.J);
        held.Add(Keys.Menu);
        Assert(!chord.Pressed(parsed, held.Contains), "extra modifier does not trigger");
        foreach (string text in new[] { "", "Ctrl+", "C+C", "Ctrl+Ctrl+A", "Ctrl++A", "Win+L", "Alt+F4", "Ctrl+Alt+Delete",
            "Alt+65536", "Alt+999999", "Alt+65", "Ctrl+A, B", "Unknown+Alt, C" })
            Assert(!Hotkey.TryParse(text, out parsed), "unsupported shortcut rejected: " + text);
        File.WriteAllText(path, "Ctrl++C");
        Assert(Hotkey.Load(path).Display == "Alt+C", "invalid persisted shortcut falls back safely");
        File.WriteAllText(path, new string('X', 4097));
        Assert(Hotkey.Load(path).Display == "Alt+C", "oversized shortcut settings are rejected");
    }

    private static void VerifyFillModes()
    {
        var entry = new VaultEntry { User = "DemoUser", Password = "DemoPassword" };
        var both = FillRequest.FromEntry(entry, FillMode.Both);
        var user = FillRequest.FromEntry(entry, FillMode.Username);
        var password = FillRequest.FromEntry(entry, FillMode.Password);
        Assert(both.Username == entry.User && both.Password == entry.Password, "pair passes both fields");
        Assert(user.Username == entry.User && user.Password == null, "username only omits password");
        Assert(password.Username == null && password.Password == entry.Password, "password only omits username");
        Assert(FillRequest.PasswordOnly("demo").Mode == FillMode.Password, "generator only targets passwords");

        entry.User = "";
        Assert(FillRequest.FromEntry(entry, FillMode.Password).Password == entry.Password, "password without username");
        bool rejected = false;
        try { FillRequest.FromEntry(entry, FillMode.Username); }
        catch (InvalidOperationException) { rejected = true; }
        Assert(rejected, "missing username cannot clear a field or fall back to password");
    }

    private static void VerifyInputDiscovery()
    {
        var clock = Stopwatch.StartNew();
        int reads = 0;
        string found = InputDiscovery.Wait(() =>
        {
            if (++reads < 3) throw new InvalidOperationException("partial accessibility tree");
            return clock.ElapsedMilliseconds < 550 ? "username" : "username/password";
        }, value => value, value => value == "username" ? 750 : 250, () => true).GetAwaiter().GetResult();
        Assert(found == "username/password", "wait for a stable complete tree on cold initialization");
        bool canceled = false;
        var cancelClock = Stopwatch.StartNew();
        try
        {
            InputDiscovery.Wait(() => "field", value => value, value => 750,
                () => cancelClock.ElapsedMilliseconds < 150).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { canceled = true; }
        Assert(canceled, "cancel discovery while waiting when the target changes");
        bool ambiguous = false;
        try
        {
            InputDiscovery.Wait<string>(() => { throw new InvalidOperationException("ambiguous"); },
                value => value, value => 250, () => true).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException error) { ambiguous = error.Message == "ambiguous"; }
        Assert(ambiguous, "a permanently ambiguous form stays blocked");

        var area = new System.Drawing.Rectangle(-1920, 0, 1920, 1080);
        var size = new System.Drawing.Size(384, 328);
        foreach (var anchor in new[] { new System.Drawing.Rectangle(-1700, 200, 320, 40),
            new System.Drawing.Rectangle(-440, 960, 320, 40), new System.Drawing.Rectangle(-1900, 500, 320, 40) })
        {
            var bounds = new System.Drawing.Rectangle(PopupPlacement.Locate(anchor, size, area), size);
            Assert(area.Contains(bounds), "popup remains in the monitor working area");
            Assert(!bounds.IntersectsWith(anchor), "popup avoids covering the input when there is room");
        }
    }

    private static void VerifyLegacyBrowserCleanup(string dir, string vaultPath)
    {
        string manifest = Path.Combine(dir, "browser-host.json");
        string settings = Path.Combine(dir, "browser-options.json");
        byte[] before = File.ReadAllBytes(vaultPath);
        File.WriteAllText(manifest, "{}");
        File.WriteAllText(settings, "{\"useExtension\":true}");
        LegacyBrowserCleanup.Remove(dir);
        Assert(!File.Exists(manifest) && !File.Exists(settings), "obsolete browser configuration is removed");
        Assert(File.ReadAllBytes(vaultPath).SequenceEqual(before), "obsolete settings cleanup preserves encrypted vault bytes");
    }

    private static void VerifyBrowserBinding()
    {
        var captured = new BrowserTarget { Window = (IntPtr)1, ProcessId = 7, Url = "https://example.com/login", Origin = "https://example.com", DocumentId = new[] { 1, 2, 3 } };
        var current = new BrowserTarget { Window = (IntPtr)1, ProcessId = 7, Url = "https://example.com/login", Origin = "https://example.com", DocumentId = new[] { 1, 2, 3 } };
        Assert(captured.MatchesDocument(current), "unchanged browser document matches");
        var pageUrl = new Uri("https://www.example.com:8443/login?next=https://example.com/start");
        Assert(BrowserTarget.MatchesAddress("example.com:8443/login?next=https://example.com/start", pageUrl),
            "Chrome may hide HTTPS and www in address display");
        Assert(BrowserTarget.MatchesAddress(pageUrl.AbsoluteUri, pageUrl), "full address display matches");
        Assert(!BrowserTarget.MatchesAddress("https://example.com:8443/login?next=https://example.com/start", pageUrl),
            "an explicitly different HTTPS origin does not match");
        Assert(!BrowserTarget.MatchesAddress("http://www.example.com:8443/login?next=https://example.com/start", pageUrl),
            "insecure address does not match");
        Assert(!BrowserTarget.MatchesAddress("www.example.com:9443/login?next=https://example.com/start", pageUrl),
            "different port does not match");
        Assert(!BrowserTarget.MatchesAddress("www.example.com:8443/other", pageUrl),
            "different page path does not match");
        current.DocumentId = new[] { 1, 2, 4 };
        Assert(!captured.MatchesDocument(current), "another tab or reload at the same URL is rejected");
        current.DocumentId = captured.DocumentId; current.Url = "https://example.com/other";
        Assert(!captured.MatchesDocument(current), "same-origin navigation is rejected during filling");
        current.Url = captured.Url; current.Window = (IntPtr)2;
        Assert(!captured.MatchesDocument(current), "another browser window is rejected");
        current.Window = captured.Window; current.ProcessId = 8;
        Assert(!captured.MatchesDocument(current), "another browser process is rejected");
    }

    private static void VerifyIdentityReuse(string dir)
    {
        string path = Path.Combine(dir, "app-reuse.softvault");
        string file = Path.Combine(dir, "TestClient.exe");
        const string master = "Fake identity cache master";
        File.WriteAllText(file, "first");
        var target = new DesktopTarget { Path = file, ProcessId = 51, StartedTicks = 100 };
        var cache = new ApplicationIdentityCache();
        target.Hash = cache.Fingerprint(target);
        string original = target.Hash;
        Assert(object.ReferenceEquals(original, cache.Fingerprint(target)), "same running application reuses digest");
        target.StartedTicks++;
        Assert(!object.ReferenceEquals(original, cache.Fingerprint(target)), "process restart invalidates cached identity");
        var entry = new VaultEntry { Id = Guid.NewGuid().ToString("N"), Name = "Fake account",
            User = "fake", Password = "FakeOnly42!", Notes = "Test Client" };
        using (var vault = VaultSession.Open(path, master, true))
        {
            vault.Save(entry);
            Assert(vault.RememberMatches(target, new[] { entry.Id }), "remember unique note match");
            Assert(!vault.RememberMatches(target, new[] { entry.Id }), "remembering a match twice does not rewrite it");
            Assert(!Encoding.UTF8.GetString(vault.Snapshot()).Contains("TestClient.exe"), "app association stays encrypted");
        }
        using (var vault = VaultSession.Open(path, master, false))
        {
            var reopened = vault.Entries.Single();
            Assert(reopened.MatchedByNotes && target.Matches(reopened), "note match survives restart without catalog");
            Assert(vault.Merge(new System.Collections.Generic.List<VaultEntry> { entry }) == 0, "older notes-only backup does not duplicate account");
            DateTime time = File.GetLastWriteTimeUtc(file);
            File.Delete(file);
            File.WriteAllText(file, "other");
            File.SetLastWriteTimeUtc(file, time);
            target.Hash = cache.Fingerprint(target);
            Assert(target.Hash != original && !target.Matches(reopened), "replacement with equal length and timestamp needs verification");
            Assert(!vault.RememberMatches(target, new[] { entry.Id }), "automatic recognition cannot override existing pin");
            var copy = reopened.Copy();
            copy.SetNotes("Different app");
            Assert(copy.AppPath == null && copy.AppHash == null && !copy.MatchedByNotes, "edited notes invalidate auto match");
            copy = reopened.Copy();
            copy.MatchedByNotes = false;
            copy.SetNotes("Different app");
            Assert(copy.AppPath == file, "edited notes preserve explicit binding");
        }
    }

    private static void VerifyApplicationUpdate(string dir)
    {
        string path = Path.Combine(dir, "application-update.softvault");
        string application = Path.Combine(dir, "DemoApp.exe");
        string previous = new string('a', 64), current = new string('b', 64);
        var target = new DesktopTarget { Path = application, Hash = current };
        using (var session = VaultSession.Open(path, "Fake application test master", true))
        {
            for (int index = 0; index < 3; index++)
                session.Save(new VaultEntry { Id = Guid.NewGuid().ToString("N"), Name = "Demo " + index,
                    User = "fake-user-" + index, Password = "FakePassword42!", Notes = "Keep these notes",
                    AppPath = index == 2 ? Path.Combine(dir, "OtherApp.exe") : application, AppHash = previous });
            Assert(!target.Matches(session.Entries[0]), "changed executable remains blocked before confirmation");
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool rejected = false;
                try { session.UpdateAppHash(application, current); }
                catch (IOException) { rejected = true; }
                Assert(rejected && session.Entries.All(item => item.AppHash == previous), "failed save leaves all bindings intact");
            }
            session.UpdateAppHash(application.ToUpperInvariant(), current);
            Assert(session.Entries.Count == 3 && target.Matches(session.Entries[0]) && target.Matches(session.Entries[1]),
                "confirmed update restores all accounts for the same application");
            Assert(session.Entries[2].AppHash == previous && !target.Matches(session.Entries[2]), "other application remains unchanged");
            Assert(session.Entries.All(item => item.Password == "FakePassword42!" && item.Notes == "Keep these notes"), "account contents remain intact");
        }
        using (var reopened = VaultSession.Open(path, "Fake application test master", false))
            Assert(reopened.Entries.Count == 3 && target.Matches(reopened.Entries[0]) && reopened.Entries[2].AppHash == previous,
                "application update survives encrypted reopen");
    }

    private static void Assert(bool ok, string test)
    {
        if (!ok) throw new InvalidOperationException(test);
    }

    private static void Reject(Func<VaultSession> callback, string test)
    {
        try { using (callback()) { } }
        catch (CryptographicException) { return; }
        throw new InvalidOperationException(test);
    }
}
