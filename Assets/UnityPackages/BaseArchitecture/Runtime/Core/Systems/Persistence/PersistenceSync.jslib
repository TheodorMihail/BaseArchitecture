// Pushes the in-memory file system to IndexedDB, so files written by the game survive a reload.
var BaseArchitecturePersistenceSync = {

  $PersistenceSyncState: {
    isSyncing: false,
    isSyncQueued: false
  },

  BaseArchitecture_SyncFileSystem: function () {
    // Writes made while a push runs are covered by one more push once it ends.
    if (PersistenceSyncState.isSyncing) {
      PersistenceSyncState.isSyncQueued = true;
      return;
    }

    PersistenceSyncState.isSyncing = true;

    FS.syncfs(false, function (error) {
      PersistenceSyncState.isSyncing = false;

      if (error) {
        console.error('[PersistenceManager] Saving to IndexedDB failed: ' + error);
      }

      if (PersistenceSyncState.isSyncQueued) {
        PersistenceSyncState.isSyncQueued = false;
        _BaseArchitecture_SyncFileSystem();
      }
    });
  }
};

autoAddDeps(BaseArchitecturePersistenceSync, '$PersistenceSyncState');
mergeInto(LibraryManager.library, BaseArchitecturePersistenceSync);
