using System;
using System.IO;

namespace RadioSignal
{
    /// <summary>
    /// Where the user's own work is kept: captures, audio recordings, remotes, devices, floor plans and protocols. One
    /// folder for every build and worktree of the app on this computer, apart from the program, so that cleaning a
    /// build never deletes it.
    /// </summary>
    public static class SavedWork
    {
        private static string? _root;

        /// <summary>
        /// The folder that holds them all: LocalAppData/RadioSignal unless the app sets another
        /// (<c>SavedWork:Directory</c>). Set it before anything is read or saved.
        /// </summary>
        public static string Root
        {
            get => _root ?? DefaultRoot;
            set => _root = string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value);
        }

        private static string DefaultRoot
        {
            get
            {
                // Create: on Linux the path is empty while ~/.local/share doesn't exist, as in a new account
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolderOption.Create);
                // Still empty when it can't be made: then beside the program, as there is nowhere better
                return local.Length == 0 ? AppContext.BaseDirectory : Path.Combine(local, "RadioSignal");
            }
        }

        /// <summary>The folder for one kind of work, such as "Captures", made if it isn't there.</summary>
        public static string Folder(string name)
        {
            string dir = Path.Combine(Root, name);
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
