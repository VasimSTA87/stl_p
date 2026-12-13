using System.Collections.Generic;

namespace STL.Editor
{
    internal sealed class LocalizationService
    {
        private readonly Dictionary<string, string[]> labels = new Dictionary<string, string[]>
        {
            { "ru", new[] { "Файл", "Проект", "Редактирование", "Настройки", "Запуск" } },
            { "en", new[] { "File", "Project", "Edit", "Settings", "Run" } },
            { "uk", new[] { "Файл", "Проєкт", "Редагування", "Налаштування", "Запуск" } },
            { "de", new[] { "Datei", "Projekt", "Bearbeiten", "Einstellungen", "Start" } },
            { "es", new[] { "Archivo", "Proyecto", "Editar", "Configuración", "Ejecutar" } },
            { "fr", new[] { "Fichier", "Projet", "Édition", "Paramètres", "Exécuter" } }
        };

        public string[] GetMainMenuLabels(string language)
        {
            string[] result;
            if (!labels.TryGetValue(language ?? "ru", out result))
                result = labels["ru"];
            return result;
        }
    }
}
