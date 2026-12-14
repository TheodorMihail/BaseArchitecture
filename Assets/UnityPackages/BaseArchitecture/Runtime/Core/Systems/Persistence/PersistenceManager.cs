using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace BaseArchitecture.Core
{
    /// <summary>
    /// Marker interface for types persisted via IPersistenceManager.
    /// </summary>
    public interface ISaveData
    {
    }

    /// <summary>
    /// Save data that carries the version it was written with, so a build can discard data it can no
    /// longer read. Opt-in: plain ISaveData is loaded with Load and is never version checked.
    /// </summary>
    public interface IVersionedSaveData : ISaveData
    {
        /// <summary>The version the stored data was written with. 0 means it predates versioning.</summary>
        int Version { get; set; }
    }

    public interface IPersistenceManager
    {
        bool Exists(string key);
        T Load<T>(string key) where T : class, ISaveData, new();

        /// <summary>
        /// Loads data, replacing it with an empty instance when the stored version differs from the
        /// one this build writes. Each key is versioned on its own, so discarding one leaves the rest.
        /// </summary>
        T LoadVersioned<T>(string key, int currentVersion) where T : class, IVersionedSaveData, new();
        void Save<T>(string key, T data) where T : class, ISaveData;
        void Delete(string key);
    }

    /// <summary>
    /// Default local implementation: all keys are stored together in a single JSON file on disk.
    /// A networked/backend implementation can be added later as a separate class implementing IPersistenceManager.
    /// Unreadable data never throws: it is logged, copied aside next to the file and started empty.
    /// </summary>
    public class PersistenceManager : IPersistenceManager
    {
        private const string TempFileSuffix = ".tmp";

        /// <summary>The bad file's path and the time it was set aside, so repeated failures keep apart.</summary>
        private const string CorruptCopyPathFormat = "{0}.{1:yyyyMMdd-HHmmss}.corrupt";

        private readonly string _filePath;
        private readonly string _tempFilePath;
        private readonly Dictionary<string, string> _entries;

        public PersistenceManager(string filePath = null)
        {
            _filePath = filePath ?? Path.Combine(Application.persistentDataPath, "SaveData.json");
            _tempFilePath = _filePath + TempFileSuffix;
            _entries = ReadEntries();
        }

        public bool Exists(string key) => _entries.ContainsKey(key);

        public T Load<T>(string key) where T : class, ISaveData, new()
        {
            if (!_entries.TryGetValue(key, out string json))
            {
                return new T();
            }

            try
            {
                return JsonConvert.DeserializeObject<T>(json) ?? new T();
            }
            catch (JsonException exception)
            {
                this.LogError($"Could not read the save data under {key}, starting it empty.", exception);
                KeepCorruptCopy(_filePath);

                // Dropped so the failure is reported once, the copy still holds it.
                _entries.Remove(key);
                return new T();
            }
        }

        /// <remarks>A member missing from the stored JSON keeps its default, so data written before
        /// the version field existed loads as version 0. Leave a type's current version at 0 until its
        /// contents stop being usable and such data is still accepted.</remarks>
        public T LoadVersioned<T>(string key, int currentVersion) where T : class, IVersionedSaveData, new()
        {
            T data = Load<T>(key);

            if (data.Version == currentVersion)
            {
                return data;
            }

            // Nothing stored means nothing was discarded, so only a real replacement is reported.
            if (Exists(key))
            {
                data.LogWarning($"Discarding save data written by version {data.Version}, this build expects {currentVersion}.");
            }

            var replacement = new T { Version = currentVersion };
            Save(key, replacement);

            return replacement;
        }

        public void Save<T>(string key, T data) where T : class, ISaveData
        {
            _entries[key] = JsonConvert.SerializeObject(data);
            Flush();
        }

        public void Delete(string key)
        {
            if (_entries.Remove(key))
            {
                Flush();
            }
        }

        private Dictionary<string, string> ReadEntries()
        {
            // Only the temp file is left when the very first write stopped before its move.
            string sourcePath = File.Exists(_filePath) ? _filePath : _tempFilePath;

            if (!File.Exists(sourcePath))
            {
                return new Dictionary<string, string>();
            }

            try
            {
                return JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(sourcePath)) ?? new Dictionary<string, string>();
            }
            catch (Exception exception) when (IsStorageException(exception))
            {
                this.LogError($"Could not read {sourcePath}, starting it empty.", exception);
                KeepCorruptCopy(sourcePath);
                return new Dictionary<string, string>();
            }
        }

        /// <summary>Kept so unreadable data can still be recovered by hand.</summary>
        private void KeepCorruptCopy(string sourcePath)
        {
            if (!File.Exists(sourcePath))
            {
                return;
            }

            string copyPath = string.Format(CorruptCopyPathFormat, sourcePath, DateTime.Now);

            try
            {
                File.Copy(sourcePath, copyPath, true);
                this.LogWarning($"Kept a copy of the unreadable data at {copyPath}.");
                SyncBrowserStorage();
            }
            catch (Exception exception) when (IsStorageException(exception))
            {
                this.LogError($"Could not keep a copy of {sourcePath}.", exception);
            }
        }

        /// <summary>Written to a temp file and swapped in, so a write cut off halfway leaves the previous
        /// file whole.</summary>
        private void Flush()
        {
            try
            {
                string directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(_tempFilePath, JsonConvert.SerializeObject(_entries));
                MoveTempFileIntoPlace();
            }
            catch (Exception exception) when (IsStorageException(exception))
            {
                // The entries stay in memory, so the next save writes them again.
                this.LogError($"Could not write {_filePath}.", exception);
                return;
            }

            SyncBrowserStorage();
        }

        /// <summary>Delete then move rather than a replace call, which not every player supports. A stop
        /// between the two leaves only the temp file, which the next read picks up.</summary>
        private void MoveTempFileIntoPlace()
        {
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }

            File.Move(_tempFilePath, _filePath);
        }

        private static bool IsStorageException(Exception exception)
        {
            return exception is IOException || exception is UnauthorizedAccessException || exception is JsonException
                || exception is NotSupportedException;
        }

        /// <summary>A browser build keeps files in memory until they are pushed to IndexedDB, so each
        /// write is pushed straight away to survive a reload.</summary>
        private static void SyncBrowserStorage()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            BaseArchitecture_SyncFileSystem();
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")]
        private static extern void BaseArchitecture_SyncFileSystem();
#endif
    }
}
