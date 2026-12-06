using System;
using System.Collections.Generic;
using System.Globalization;

namespace FocusMixer
{
    /// <summary>
    /// Language for texts coming from the program itself (tray menu, overlay, notifications).
    /// The window is translated via src/Ui/i18n.json; this table covers the tray menu and the overlay.
    /// "auto" follows the Windows display language, otherwise English.
    /// </summary>
    static class L
    {
        // Same codes as in src/Ui/i18n.json
        public static readonly string[] Supported = { "de", "en", "fr", "es", "it", "pt", "nl", "pl", "tr", "ru", "ja", "zh" };

        // The German text is the key; T(de, en) passes the English text as fallback
        static readonly string[] Keys = {
            "Keine App im Fokus", "Klicke zuerst ein Programm an", "Spielt gerade keinen Ton ab", "Beispiel-App",
            "Kein Ausgabegerät", "Systemsounds", "Unbekannte App", "Stumm",
            "Mixer öffnen", "Focus Mixer deaktivieren", "Beenden",
            "Update verfügbar", "Focus Mixer {0} ist da. Klicke hier, um es zu installieren.", "Unbekanntes Gerät", "Ausgabegerät", "Alle anderen Apps", "Lautstärke ist festgesetzt"
        };

        static readonly Dictionary<string, string[]> Table = new Dictionary<string, string[]> {
            { "fr", new[] { "Aucune application active", "Cliquez d’abord sur un programme", "Ne joue aucun son", "Application d’exemple",
                            "Aucun périphérique de sortie", "Sons système", "Application inconnue", "Muet",
                            "Ouvrir le mixeur", "Désactiver Focus Mixer", "Quitter",
                            "Mise à jour disponible", "Focus Mixer {0} est disponible. Cliquez ici pour l’installer.", "Périphérique inconnu", "Périphérique de sortie", "Toutes les autres applications", "Le volume est verrouillé" } },
            { "es", new[] { "Ninguna app en primer plano", "Primero haz clic en un programa", "No reproduce sonido", "App de ejemplo",
                            "Sin dispositivo de salida", "Sonidos del sistema", "App desconocida", "Silencio",
                            "Abrir mezclador", "Desactivar Focus Mixer", "Salir",
                            "Actualización disponible", "Focus Mixer {0} ya está disponible. Haz clic aquí para instalarlo.", "Dispositivo desconocido", "Dispositivo de salida", "Todas las demás apps", "El volumen está bloqueado" } },
            { "it", new[] { "Nessuna app in primo piano", "Fai prima clic su un programma", "Non riproduce audio", "App di esempio",
                            "Nessun dispositivo di uscita", "Suoni di sistema", "App sconosciuta", "Muto",
                            "Apri mixer", "Disattiva Focus Mixer", "Chiudi",
                            "Aggiornamento disponibile", "Focus Mixer {0} è disponibile. Fai clic qui per installarlo.", "Dispositivo sconosciuto", "Dispositivo di uscita", "Tutte le altre app", "Volume bloccato" } },
            { "pt", new[] { "Nenhum app em foco", "Clique primeiro em um programa", "Não está tocando som", "App de exemplo",
                            "Sem dispositivo de saída", "Sons do sistema", "App desconhecido", "Mudo",
                            "Abrir mixer", "Desativar Focus Mixer", "Sair",
                            "Atualização disponível", "O Focus Mixer {0} já está disponível. Clique aqui para instalar.", "Dispositivo desconhecido", "Dispositivo de saída", "Todos os outros apps", "Volume bloqueado" } },
            { "nl", new[] { "Geen app op de voorgrond", "Klik eerst op een programma", "Speelt geen geluid af", "Voorbeeld-app",
                            "Geen uitvoerapparaat", "Systeemgeluiden", "Onbekende app", "Gedempt",
                            "Mixer openen", "Focus Mixer uitschakelen", "Afsluiten",
                            "Update beschikbaar", "Focus Mixer {0} is uit. Klik hier om te installeren.", "Onbekend apparaat", "Uitvoerapparaat", "Alle andere apps", "Volume is vergrendeld" } },
            { "pl", new[] { "Brak aktywnej aplikacji", "Najpierw kliknij program", "Nie odtwarza dźwięku", "Przykładowa aplikacja",
                            "Brak urządzenia wyjściowego", "Dźwięki systemowe", "Nieznana aplikacja", "Wyciszona",
                            "Otwórz mikser", "Wyłącz Focus Mixer", "Zamknij",
                            "Dostępna aktualizacja", "Focus Mixer {0} jest już dostępny. Kliknij tutaj, aby zainstalować.", "Nieznane urządzenie", "Urządzenie wyjściowe", "Wszystkie pozostałe aplikacje", "Głośność jest zablokowana" } },
            { "tr", new[] { "Odakta uygulama yok", "Önce bir programa tıkla", "Şu anda ses çalmıyor", "Örnek uygulama",
                            "Çıkış aygıtı yok", "Sistem sesleri", "Bilinmeyen uygulama", "Sessiz",
                            "Mikseri aç", "Focus Mixer'ı devre dışı bırak", "Çık",
                            "Güncelleme mevcut", "Focus Mixer {0} çıktı. Yüklemek için buraya tıkla.", "Bilinmeyen aygıt", "Çıkış aygıtı", "Diğer tüm uygulamalar", "Ses kilitli" } },
            { "ru", new[] { "Нет активного приложения", "Сначала нажмите на программу", "Сейчас не воспроизводит звук", "Пример приложения",
                            "Нет устройства вывода", "Системные звуки", "Неизвестное приложение", "Без звука",
                            "Открыть микшер", "Отключить Focus Mixer", "Выйти",
                            "Доступно обновление", "Вышел Focus Mixer {0}. Нажмите здесь, чтобы установить.", "Неизвестное устройство", "Устройство вывода", "Все остальные приложения", "Громкость заблокирована" } },
            { "ja", new[] { "前面のアプリがありません", "先にプログラムをクリックしてください", "音は再生されていません", "サンプルアプリ",
                            "出力デバイスなし", "システム音", "不明なアプリ", "ミュート",
                            "ミキサーを開く", "Focus Mixer を無効にする", "終了",
                            "アップデートがあります", "Focus Mixer {0} が公開されました。クリックしてインストールします。", "不明なデバイス", "出力デバイス", "他のすべてのアプリ", "音量はロックされています" } },
            { "zh", new[] { "没有前台应用", "请先点击一个程序", "当前没有播放声音", "示例应用",
                            "无输出设备", "系统声音", "未知应用", "静音",
                            "打开混音器", "停用 Focus Mixer", "退出",
                            "有可用更新", "Focus Mixer {0} 已发布。点击此处进行安装。", "未知设备", "输出设备", "所有其他应用", "音量已锁定" } }
        };

        static volatile string mode = "auto";

        public static bool IsValid(string value)
        {
            return value == "auto" || Array.IndexOf(Supported, value) >= 0;
        }

        public static void Set(string value)
        {
            mode = IsValid(value) ? value : "auto";
        }

        /// <summary>Current language code (de, en, fr …).</summary>
        public static string Code
        {
            get
            {
                string m = mode;
                if (m != "auto") return m;
                string sys = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                return Array.IndexOf(Supported, sys) >= 0 ? sys : "en";
            }
        }

        public static string T(string de, string en)
        {
            string c = Code;
            if (c == "de") return de;
            if (c == "en") return en;
            string[] row;
            int i = Array.IndexOf(Keys, de);
            if (i >= 0 && Table.TryGetValue(c, out row) && i < row.Length) return row[i];
            return en;
        }
    }
}
