using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Editing;

public sealed class UndoRedoManager
{
    private readonly Stack<SchematicDocument> _undoStack = new();
    private readonly Stack<SchematicDocument> _redoStack = new();
    private readonly int _maxDepth;

    public UndoRedoManager(int maxDepth = 64)
    {
        _maxDepth = maxDepth;
    }

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public void PushUndoState(SchematicDocument current)
    {
        _undoStack.Push(current.Clone());
        _redoStack.Clear();

        if (_undoStack.Count > _maxDepth)
        {
            var items = _undoStack.ToArray();
            _undoStack.Clear();
            for (int i = _maxDepth - 1; i >= 0; i--)
                _undoStack.Push(items[i]);
        }
    }

    public SchematicDocument? Undo(SchematicDocument current)
    {
        if (_undoStack.Count == 0) return null;
        _redoStack.Push(current.Clone());
        return _undoStack.Pop();
    }

    public SchematicDocument? Redo(SchematicDocument current)
    {
        if (_redoStack.Count == 0) return null;
        _undoStack.Push(current.Clone());
        return _redoStack.Pop();
    }

    public void Clear()
    {
        _undoStack.Clear();
        _redoStack.Clear();
    }
}
