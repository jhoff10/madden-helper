using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

// The options in the menu of the icon near the clock. Each one is simply on or off, and is remembered in the most
// ordinary place for it: a desktop shortcut, a Windows startup entry, and a small file next to the app.

namespace FantasyDraftHelper
{
    /// <summary>
    /// "Turn on and off with Alt+2": a desktop shortcut to the app that carries the key combination. Windows itself
    /// listens for the keys, so they work inside the game and the app does not have to be running.
    /// </summary>
    static class HotKey
    {
        /// <summary>Tells the app that it was started by the shortcut: one press turns it on, the next one turns it off.</summary>
        public const string Flag = "--toggle";

        static string Desktop => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Fantasy Draft Helper.lnk");

        /// <summary>The shortcut exists and leads to this copy of the app.</summary>
        public static bool Enabled
        {
            get => LeadsHere(Desktop);
            set
            {
                if (value)
                    Create(Desktop);
                else if (LeadsHere(Desktop))
                    File.Delete(Desktop);
            }
        }

        // Windows' own scripting object can read and write shortcuts, so no extra library is needed.
        static object Open(string path)
        {
            var type = Type.GetTypeFromProgID("WScript.Shell", true);
            return type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, Activator.CreateInstance(type), new object[] { path });
        }
        static object Get(object link, string name) => link.GetType().InvokeMember(name, BindingFlags.GetProperty, null, link, null);
        static void Set(object link, string name, object value) => link.GetType().InvokeMember(name, BindingFlags.SetProperty, null, link, new[] { value });

        internal static bool LeadsHere(string path)
        {
            try
            {
                return File.Exists(path) && Application.ExecutablePath.Equals(Get(Open(path), "TargetPath") as string, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e)
            {
                Log.Write("Could not read the shortcut: " + e.Message);
                return false;
            }
        }

        internal static void Create(string path)
        {
            var link = Open(path);
            Set(link, "TargetPath", Application.ExecutablePath);
            Set(link, "Arguments", Flag);
            Set(link, "WorkingDirectory", Path.GetDirectoryName(Application.ExecutablePath));
            Set(link, "Description", "Turns the ages on the Madden draft list on and off");
            Set(link, "Hotkey", "Alt+2");
            link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
        }
    }

    /// <summary>
    /// "Open automatically with Madden": a per-user Windows startup entry that waits quietly for the game.
    /// It is listed under Startup apps in Windows Settings, and unticking the menu item removes it.
    /// </summary>
    static class AutoStart
    {
        /// <summary>Tells the app that Windows started it: show nothing until the game is running.</summary>
        public const string Flag = "--wait";

        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "Fantasy Draft Helper";
        static string Command => "\"" + Application.ExecutablePath + "\" " + Flag;

        public static bool Enabled
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(Key))
                    return k != null && Command.Equals(k.GetValue(Name) as string, StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Key))
                    if (value)
                        k.SetValue(Name, Command);
                    else
                        k.DeleteValue(Name, false);
            }
        }
    }

    /// <summary>
    /// "Keep the PC awake while Madden is open", remembered as a small file next to the app that exists only when it is
    /// switched on. If the PC goes to sleep with Madden open, EA's anti-cheat can crash, and then Madden does not start
    /// again until Windows is restarted.
    /// </summary>
    static class Awake
    {
        static readonly string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "KeepAwake.txt");

        public static bool On
        {
            get => File.Exists(path);
            set
            {
                try
                {
                    if (value)
                        File.WriteAllText(path, "The PC and its screen stay on while Madden is open. Delete this file, or untick the menu item, to stop that.");
                    else
                        File.Delete(path);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>"Ages move with the list", remembered as a small file next to the app that exists only when it is switched off.</summary>
    static class Moving
    {
        static readonly string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "HideWhileScrolling.txt");

        public static bool On
        {
            get => !File.Exists(path);
            set
            {
                try
                {
                    if (value)
                        File.Delete(path);
                    else
                        File.WriteAllText(path, "Ages hide while the list is scrolling. Delete this file, or tick the menu item again, to have them move with it.");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
