namespace ACZRuLauncher
{
    /// <summary>Окно не закрывается, пока пишутся файлы: оборванную запись лаунчер починит, но игра до этого может не запуститься.</summary>
    public sealed partial class MainViewModel
    {
        private const string WritingText = "Дождитесь конца записи. Если закрыть лаунчер сейчас, игра может не запуститься.";
        /// <summary>Что сказать, если окно закрывают сейчас; null — закрывать можно.</summary>
        private string? _busyText;

        private string _closeNote = "";
        /// <summary>Заметная строка под полосой: почему окно не закрылось.</summary>
        public string CloseNote { get => _closeNote; private set { if (Set(ref _closeNote, value)) Raise(nameof(CloseNoteVisible)); } }
        public bool CloseNoteVisible => CloseNote.Length > 0;

        /// <summary>Окно закрывают. false — нельзя, причина уже в окне.</summary>
        public bool MayClose()
        {
            if (_busyText == null) return true;
            AboutOpen = InfoOpen = false;                                          // они закрывают строку собой
            CloseNote = _busyText;
            return false;
        }

        private void WriteDone() { _busyText = null; CloseNote = ""; }
    }
}
