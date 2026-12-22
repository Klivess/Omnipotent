using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace Omnipotent.Services.OmniStartupManager
{
    public class OmniStartupManager : OmniService
    {
        public OmniStartupManager()
        {
            name = "Omnipotent Startup Manager";
            threadAnteriority = ThreadAnteriority.Critical;
        }

        // Prepares directories and files, then stops: there is nothing for it to keep doing.
        public override bool RunsToCompletion => true;

        protected override void ServiceMain()
        {
            int directoriesCreated = 0;
            int filesCreated = 0;
            try
            {
                FieldInfo[] fi = typeof(OmniPaths.GlobalPaths).GetFields(BindingFlags.Static | BindingFlags.Public);
                //seperate directories
                List<string> directories = new();
                List<string> files = new();
                //Get each prerequisite path
                foreach (FieldInfo info in fi)
                {
                    string path = "";
                    try
                    {
                        //path
                        path = OmniPaths.GetPath(info.GetValue(null) as string);

                        //if empty, must be a directory
                        if (Path.GetExtension(path) == "")
                        {
                            directories.Add(path);
                        }
                        //If not, probably a file
                        else
                        {
                            files.Add(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        ServiceLogError(ex, "Couldn't translate prerequisite file: " + path);
                    }
                }
                //Loop over directories first, make directories first
                //Make sure top-level directories are made first, sorta ducttape
                directories = directories.OrderBy(k => k.Length).ToList();
                foreach (string dir in directories)
                {
                    if (Directory.Exists(OmniPaths.GetPath(dir)) == false)
                    {
                        Directory.CreateDirectory(dir);
                        directoriesCreated++;
                    }
                }
                //Now, make prereq files
                foreach (string file in files)
                {
                    if (CreateEmptyFileIfMissing(OmniPaths.GetPath(file)))
                    {
                        filesCreated++;
                    }
                }
                //Check if application is running on administrator
                Task task = new(async () =>
                {
                    if (!OmniPaths.IsUserAdministrator())
                    {
                        await ExecuteServiceMethod<KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", "Omnipotent is not running as administrator. Please run as administrator!!!");
                        ServiceLog("Omnipotent is not running as administrator. Please run as administrator!!!");
                    }
                });
                task.Start();
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Couldn't create prerequisites.");
            }

            if (directoriesCreated > 0 || filesCreated > 0)
            {
                ServiceLog($"Prerequisites process complete: {directoriesCreated} directories created, {filesCreated} files created.");
            }

            //When ALL startup tasks are done.
            this.TerminateService();
        }

        /// <summary>Creates the file and closes it again, so the service that owns it can open it straight away.</summary>
        /// <returns>False if the file was already there; it is then left as it is.</returns>
        internal static bool CreateEmptyFileIfMissing(string path)
        {
            if (File.Exists(path)) return false;
            try
            {
                // CreateNew: boot only waits 30 s for this service, so the owner may write the file first.
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                return false;
            }
        }
    }
}
