using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Zenject;

namespace BaseArchitecture.Core
{
    /// <summary>
    /// Async scene loading, raising events around the transition.
    /// </summary>
    public interface IScenesManager : IInitializable, IDisposable
    {
        event Action<string> OnSceneLoadStarted;
        event Action<string> OnSceneLoaded;
        void LoadScene(string sceneLoad,  params object[] sceneParams);
        void ReloadCurrentScene();

        /// <summary>Parameters passed to the most recent LoadScene call, read by the loaded scene.</summary>
        object[] PendingSceneParams { get; }
    }

    /// <summary>
    /// Covers the screen around a scene load. Optional: without a binding, scenes load straight away.
    /// </summary>
    public interface ISceneTransition
    {
        /// <summary>Completes once the screen is fully covered; the load starts after it.</summary>
        UniTask Cover();

        /// <summary>Called once the new scene is loaded and active.</summary>
        void Reveal();
    }

    public class ScenesManager : IScenesManager
    {
        [InjectOptional] private readonly ISceneTransition _sceneTransition;

        public object[] PendingSceneParams => _pendingSceneParams;
        private object[] _pendingSceneParams;

        public event Action<string> OnSceneLoaded;
        public event Action<string> OnSceneLoadStarted;


        private CancellationTokenSource _cancellationTokenSource;

        public void Initialize()
        {
            _cancellationTokenSource = new CancellationTokenSource();
        }

        public void Dispose()
        {
            _cancellationTokenSource?.CancelAndDispose();
        }

        public void LoadScene(string sceneName, params object[] sceneParams)
        {
            if (string.IsNullOrEmpty(sceneName))
            {
                Debug.LogError("Scene name is null or empty!");
                return;
            }

            Debug.Log($"Load Scene: {sceneName}");
            _pendingSceneParams = sceneParams.Length > 0 ? sceneParams : null;
            LoadSceneAfterCover(sceneName).Forget();
        }

        private async UniTaskVoid LoadSceneAfterCover(string sceneName)
        {
            var token = _cancellationTokenSource.Token;

            if (_sceneTransition != null)
            {
                bool isCanceled = await _sceneTransition.Cover().AttachExternalCancellation(token)
                    .SuppressCancellationThrow();

                if (isCanceled)
                {
                    return;
                }
            }

            OnSceneLoadStarted?.Invoke(sceneName);
            var asyncOperation = UnityEngine.SceneManagement.SceneManager.LoadSceneAsync(sceneName);

            asyncOperation.completed += (obj) =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                Debug.Log($"Load Scene: {sceneName} - Scene loaded Finished!");
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByName(sceneName);
                UnityEngine.SceneManagement.SceneManager.SetActiveScene(scene);
                OnSceneLoaded?.Invoke(scene.name);
                _sceneTransition?.Reveal();
            };
        }

        public void ReloadCurrentScene()
        {
            Scene scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            LoadScene(scene.name, _pendingSceneParams);
        }
    }
}