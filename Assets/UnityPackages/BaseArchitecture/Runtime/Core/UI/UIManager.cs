using Cysharp.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using Zenject;

namespace BaseArchitecture.Core
{
    public enum UIDisplayTypes
    {
        Queue,     // Wait for existing active UIComponent to close
        Parallel, // Allow multiple active UIComponents in category
        Replace,  // Replace existing active UIComponent in category
    }

    /// <summary>
    /// Shows and closes Screens and HUDs. Showing a Screen can be awaited and can return a result;
    /// showing a HUD returns immediately.
    /// ⚠ It holds a container reference, so every scene installer must call UpdateDIContainer. Without
    /// that, anything shown after a scene load resolves against the previous scene's container.
    /// </summary>
    public interface IUIManager : IInitializable, IDisposable
    {
        /// <summary>Raised when a Screen's View is created and its Controller initialized.</summary>
        event Action OnScreenReady;

        /// <summary>True while a requested Screen or HUD has no View yet.</summary>
        bool IsLoadingViews { get; }

        void UpdateDIContainer(DiContainer container);

        void ShowHUD<T>(UIDisplayTypes showType = UIDisplayTypes.Parallel) where T : IHUD;
        void ShowHUD<T, TParam>(TParam param, UIDisplayTypes showType = UIDisplayTypes.Parallel) where T : IHUD;

        UniTask ShowScreen<T>(UIDisplayTypes showType = UIDisplayTypes.Queue) where T : IScreen;
        UniTask<TResult> ShowScreen<T, TResult>(UIDisplayTypes showType = UIDisplayTypes.Queue)
            where T : IScreenWithResult<TResult>
            where TResult : IScreenResult;
        UniTask ShowScreen<T, TParam>(TParam param, UIDisplayTypes showType = UIDisplayTypes.Queue)
            where T : IScreen;
        UniTask<TResult> ShowScreen<T, TParam, TResult>(TParam param, UIDisplayTypes showType = UIDisplayTypes.Queue)
            where T : IScreenWithResult<TResult>
            where TResult : IScreenResult;
    }

    public class UIManager : IUIManager
    {
        [Inject] private readonly ICustomFactory _factory;

        private DiContainer _diContainer;
        private Dictionary<string, List<IUIComponent>> _activeUIComponents;
        private CancellationTokenSource _cancellationTokenSource;

        // Closed Screen Views kept visible, without input, until the next Screen's View is ready, so
        // switching Screens never shows an empty frame.
        private readonly List<GameObject> _retainedScreenViews = new List<GameObject>();
        private int _pendingScreenCount;
        private int _pendingHUDCount;

        public bool IsLoadingViews => _pendingScreenCount > 0 || _pendingHUDCount > 0;

        public event Action OnScreenReady;

        public void Initialize()
        {
            _cancellationTokenSource = new CancellationTokenSource();
            _activeUIComponents = new Dictionary<string, List<IUIComponent>>();
        }

        public void Dispose()
        {
            _cancellationTokenSource?.CancelAndDispose();
            ReleaseActiveComponents();
        }

        /// <summary>
        /// A new container means a new scene, whose load destroyed the previous scene's Views, so the
        /// components still registered from it are released rather than handed back without a View.
        /// </summary>
        public void UpdateDIContainer(DiContainer container)
        {
            if (_diContainer != null && _diContainer != container)
            {
                ReleaseActiveComponents();
            }

            _diContainer = container;
        }

        public async void ShowHUD<T>(UIDisplayTypes showType = UIDisplayTypes.Parallel) where T : IHUD
        {
            T hud = await CreateUIComponentInstance<T>(showType);
            hud.Initialize();
        }

        public async void ShowHUD<T, TParam>(TParam param, UIDisplayTypes showType = UIDisplayTypes.Parallel) where T : IHUD
        {
            T hud = await CreateUIComponentInstance<T>(showType);
            hud.Initialize(param);
        }

        #region Screens

        public async UniTask ShowScreen<T>(UIDisplayTypes showType = UIDisplayTypes.Queue) where T : IScreen
        {
            var screen = await CreateUIComponentInstance<T>(showType);
            screen.Initialize();

            await screen.WaitForClosure();
        }

        public async UniTask<TResult> ShowScreen<T, TResult>(UIDisplayTypes showType = UIDisplayTypes.Queue)
            where T : IScreenWithResult<TResult>
            where TResult : IScreenResult
        {
            var screen = await CreateUIComponentInstance<T>(showType);
            screen.Initialize();

            await screen.WaitForClosure();
            return screen.GetResult();
        }

        public async UniTask ShowScreen<T, TParam>(TParam param, UIDisplayTypes showType = UIDisplayTypes.Queue)
            where T : IScreen
        {
            var screen = await CreateUIComponentInstance<T>(showType);
            screen.Initialize(param);

            await screen.WaitForClosure();
        }

        public async UniTask<TResult> ShowScreen<T, TParam, TResult>(TParam param, UIDisplayTypes showType = UIDisplayTypes.Queue)
            where T : IScreenWithResult<TResult>
            where TResult : IScreenResult
        {
            var screen = await CreateUIComponentInstance<T>(showType);
            screen.Initialize(param);

            await screen.WaitForClosure();
            return screen.GetResult();
        }

        #endregion

        /// <summary>Resolves the container and category for the component type, applies the display
        /// mode against the components already active in that category, then creates the instance.</summary>
        private async UniTask<T> CreateUIComponentInstance<T>(UIDisplayTypes showType) where T : IUIComponent
        {
            string containerID;
            string categoryKey;

            if (typeof(IScreen).IsAssignableFrom(typeof(T)))
            {
                containerID = IScreen.ScreensContainerID;
                categoryKey = IScreen.ScreenCategoryID;
            }
            else if (typeof(IHUD).IsAssignableFrom(typeof(T)))
            {
                containerID = IHUD.HUDContainerID;
                categoryKey = IHUD.HUDCategoryID;
            }
            else
            {
                throw new InvalidOperationException($"Unsupported UI component type: {typeof(T).Name}");
            }

            var container = _diContainer.TryResolveId<Transform>(containerID);

            if (!_activeUIComponents.ContainsKey(categoryKey))
            {
                _activeUIComponents[categoryKey] = new List<IUIComponent>();
            }

            var existingComponents = _activeUIComponents[categoryKey];
            bool isScreen = categoryKey == IScreen.ScreenCategoryID;

            // Counted from the request, so a View retained meanwhile waits for this Screen.
            if (isScreen)
            {
                _pendingScreenCount++;
            }

            switch (showType)
            {
                case UIDisplayTypes.Replace:
                    foreach (var existing in existingComponents.ToArray())
                    {
                        existing.Close();
                    }
                    existingComponents.Clear();
                    break;

                case UIDisplayTypes.Parallel:
                    foreach (var component in existingComponents)
                    {
                        if (component is T existing)
                        {
                            this.LogWarning($"UI Component of type {typeof(T).Name} is already active. Returning existing instance.");

                            if (isScreen)
                            {
                                OnPendingScreenSettled();
                            }

                            return existing;
                        }
                    }
                    break;

                case UIDisplayTypes.Queue:
                    if (existingComponents.Count > 0)
                    {
                        try
                        {
                            await UniTask.WaitUntil(() => existingComponents.Count == 0, cancellationToken: _cancellationTokenSource.Token);
                        }
                        catch {}
                    }
                    break;
            }

            T uiComponent = _factory.CreateNewObject<T>(container);
            uiComponent.OnClosed += () => OnUIComponentClosed(uiComponent);
            existingComponents.Add(uiComponent);

            if (isScreen)
            {
                TrackPendingView(uiComponent, OnPendingScreenSettled, RaiseScreenReady);
            }
            else
            {
                _pendingHUDCount++;
                TrackPendingView(uiComponent, OnPendingHUDSettled, null);
            }

            return uiComponent;
        }

        private void OnUIComponentClosed(IUIComponent uiComponent)
        {
            string categoryKey = uiComponent.UICategoryID;
            if (_activeUIComponents.ContainsKey(categoryKey))
            {
                _activeUIComponents[categoryKey].Remove(uiComponent);
            }

            if (uiComponent is IScreen && uiComponent is IViewHandoff handoff)
            {
                RetainScreenView(handoff.DetachView());
            }
        }

        /// <summary>Calls onSettled once the component's View is ready, or once it closes without one, and
        /// onReady only in the first case.</summary>
        private void TrackPendingView(IUIComponent component, Action onSettled, Action onReady)
        {
            if (component is not IViewHandoff handoff)
            {
                onSettled();
                return;
            }

            bool isSettled = false;

            void Settle()
            {
                if (isSettled)
                {
                    return;
                }

                isSettled = true;
                handoff.OnViewReady -= OnReady;
                onSettled();
            }

            void OnReady()
            {
                Settle();
                onReady?.Invoke();
            }

            handoff.OnViewReady += OnReady;
            component.OnClosed += Settle;
        }

        private void OnPendingHUDSettled()
        {
            _pendingHUDCount = Mathf.Max(_pendingHUDCount - 1, 0);
        }

        private void RaiseScreenReady()
        {
            OnScreenReady?.Invoke();
        }

        private void OnPendingScreenSettled()
        {
            _pendingScreenCount = Mathf.Max(_pendingScreenCount - 1, 0);

            if (_pendingScreenCount == 0)
            {
                DestroyRetainedScreenViews();
            }
        }

        private void RetainScreenView(GameObject view)
        {
            if (view == null)
            {
                return;
            }

            if (!view.TryGetComponent(out CanvasGroup canvasGroup))
            {
                canvasGroup = view.AddComponent<CanvasGroup>();
            }

            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
            _retainedScreenViews.Add(view);
            ReleaseRetainedViewsIfNoScreenFollows().Forget();
        }

        /// <summary>A closing flow gets one frame to request its next Screen before the retained Views
        /// go.</summary>
        private async UniTaskVoid ReleaseRetainedViewsIfNoScreenFollows()
        {
            bool isCanceled = await UniTask.NextFrame(_cancellationTokenSource.Token).SuppressCancellationThrow();

            if (!isCanceled && _pendingScreenCount == 0)
            {
                DestroyRetainedScreenViews();
            }
        }

        /// <summary>Disposes every active component without closing it, so code awaiting a Screen from an
        /// unloaded scene never resumes.</summary>
        private void ReleaseActiveComponents()
        {
            foreach (var uiComponentList in _activeUIComponents.Values)
            {
                foreach (var uiComponent in uiComponentList)
                {
                    uiComponent.Dispose();
                }
            }

            _activeUIComponents.Clear();
            _pendingScreenCount = 0;
            _pendingHUDCount = 0;
            DestroyRetainedScreenViews();
        }

        private void DestroyRetainedScreenViews()
        {
            foreach (var view in _retainedScreenViews)
            {
                if (view != null)
                {
                    UnityEngine.Object.Destroy(view);
                }
            }

            _retainedScreenViews.Clear();
        }
    }
}