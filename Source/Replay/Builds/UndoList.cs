using System;
using System.Collections.Generic;

namespace cameraTools.Replay.Builds
{
    /// <summary>
    /// The steps that put changed objects back, run last to first. A step that fails does not stop the others, and a
    /// second run does nothing.
    /// </summary>
    internal sealed class UndoList
    {
        private readonly List<Action> _steps = new();

        internal int Count => _steps.Count;

        /// <summary>Makes a change after its undo step is stored, so a change that fails halfway is still put back.</summary>
        internal void Do(Action change, Action undo)
        {
            _steps.Add(undo);
            change();
        }

        /// <summary>Runs every step and returns the errors of the steps that failed.</summary>
        internal List<Exception> Run()
        {
            List<Exception> errors = new();
            Action[] steps = _steps.ToArray();
            _steps.Clear();
            for (int index = steps.Length - 1; index >= 0; index--)
            {
                try { steps[index](); }
                catch (Exception error) { errors.Add(error); }
            }
            return errors;
        }
    }
}
