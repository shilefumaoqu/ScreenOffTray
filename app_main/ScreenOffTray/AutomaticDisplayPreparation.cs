using System;
using ScreenOffTray.Playback;

namespace ScreenOffTray
{
    internal enum AutomaticPreparationAdmission { Allowed, Blocked, WaitForIdle }

    internal sealed class AutoSetupWaitForIdleException : OperationCanceledException
    {
        internal AutoSetupWaitForIdleException() : base("Desktop input resumed before switching displays.") { }
    }

    internal sealed class AutomaticDisplayPreparation
    {
        internal const uint IdleMilliseconds = 5000;
        private bool pending, suppressNextScene, attemptFromFirstInstall;
        private DisplaySetupResult observedScene, sceneBeforeChange, attemptedScene, idleRetryScene;

        internal AutomaticDisplayPreparation(bool firstInstall)
        {
            pending = FirstInstallPending = StartsWithoutIdle = firstInstall;
        }

        internal bool FirstInstallPending { get; private set; }
        internal bool StartsWithoutIdle { get; private set; }

        internal void DisplayChanged()
        {
            if (!pending) sceneBeforeChange = observedScene;
            pending = true;
            StartsWithoutIdle = false;
        }

        internal void CloseFirstInstallGuide()
        {
            if (!FirstInstallPending) return;
            attemptedScene = observedScene;
            suppressNextScene = observedScene == null;
            ClearPending();
        }

        internal bool IsPendingFor(DisplaySetupResult scene, bool ready)
        {
            if (scene == null || !scene.SceneObserved) return false;
            observedScene = scene;
            if (suppressNextScene) {
                suppressNextScene = false;
                MarkAttempt(scene);
                return false;
            }
            if (!SameScene(attemptedScene, scene)) attemptedScene = null;
            if (!pending) return false;
            if (ready || !CanUseScene(scene) || attemptedScene != null ||
                (!FirstInstallPending && !SameScene(idleRetryScene, scene) &&
                    (sceneBeforeChange == null || SameScene(sceneBeforeChange, scene)))) {
                ClearPending();
                return false;
            }
            return true;
        }

        internal void MarkAttempt(DisplaySetupResult scene)
        {
            attemptedScene = scene;
            attemptFromFirstInstall = FirstInstallPending;
            suppressNextScene = false;
            ClearPending();
        }

        internal void WaitForIdleAgain()
        {
            idleRetryScene = attemptedScene;
            attemptedScene = null;
            pending = true;
            FirstInstallPending = attemptFromFirstInstall;
            StartsWithoutIdle = false;
        }

        private void ClearPending()
        {
            pending = false;
            FirstInstallPending = false;
            StartsWithoutIdle = false;
            idleRetryScene = null;
        }

        internal static bool CanUseScene(DisplaySetupResult scene)
        {
            return scene != null && scene.SceneObserved && scene.PhysicalOnly && !scene.MultiScreenTrial &&
                !scene.SceneUnusable && !scene.PreparationBlocked &&
                !String.IsNullOrEmpty(scene.Profile) && scene.PhysicalWidth != 0 && scene.PhysicalHeight != 0;
        }

        internal static AutomaticPreparationAdmission CheckActivity(bool startsWithoutIdle, uint desktopIdle,
            AudioSnapshot audio, PlaybackOptions options, uint physicalIdle)
        {
            if ((!startsWithoutIdle && desktopIdle < IdleMilliseconds) ||
                PlaybackProtection.Classify(audio, options, physicalIdle, false).Blocked)
                return AutomaticPreparationAdmission.WaitForIdle;
            return AutomaticPreparationAdmission.Allowed;
        }

        internal static bool SameScene(DisplaySetupResult expected, DisplaySetupResult current)
        {
            return expected != null && current != null && expected.Profile == current.Profile &&
                expected.PhysicalOnly == current.PhysicalOnly && expected.MultiScreenTrial == current.MultiScreenTrial;
        }
    }
}
