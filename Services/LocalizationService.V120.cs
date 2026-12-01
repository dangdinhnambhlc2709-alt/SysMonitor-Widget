using System.Collections.Generic;

namespace WinHardwareMonitor.Services;

public sealed partial class LocalizationService
{
    private static void RegisterV120Overrides()
    {
        Merge("vi", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — Bảng điều khiển",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "Cập nhật phần mềm — SysMonitor",
            ["MsgAlreadyRunning"] = "Ứng dụng SysMonitor đang chạy sẵn (kiểm tra khay hệ thống hoặc Overlay trên màn hình).",
            ["MsgErrorTitle"] = "SysMonitor — Lỗi",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "Xung nhịp nhân CPU hoạt động (MHz / GHz)",
            ["M_GpuClock_Title"] = "Xung nhân {0}",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "Xung nhịp nhân đồ họa thời gian thực (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "Xung bộ nhớ {0}",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "Xung nhịp bộ nhớ đồ họa VRAM (MHz / GHz)",
            ["ClockUnitLabel"] = "Đơn vị xung nhịp (MHz / GHz)",
            ["BtnSavePreset"] = "Lưu Preset...",
            ["BtnLoadPreset"] = "Tải Preset...",
            ["DlgSavePresetTitle"] = "Lưu bố cục Overlay Preset",
            ["DlgLoadPresetTitle"] = "Tải bố cục Overlay Preset",
            ["DlgPresetFilter"] = "Tệp Preset SysMonitor (*.json)|*.json"
        });

        Merge("en", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — Control Panel",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "Software Update — SysMonitor",
            ["MsgAlreadyRunning"] = "SysMonitor is already running (check the System Tray or OSD Overlay on screen).",
            ["MsgErrorTitle"] = "SysMonitor — Error",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "Active CPU core clock speed (MHz / GHz)",
            ["M_GpuClock_Title"] = "{0} Core Clock",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "Real-time GPU core clock frequency (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "{0} Memory Clock",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "Real-time GPU memory clock frequency (MHz / GHz)",
            ["ClockUnitLabel"] = "Clock Display Unit (MHz / GHz)",
            ["BtnSavePreset"] = "Save Preset...",
            ["BtnLoadPreset"] = "Load Preset...",
            ["DlgSavePresetTitle"] = "Save Overlay Layout Preset",
            ["DlgLoadPresetTitle"] = "Load Overlay Layout Preset",
            ["DlgPresetFilter"] = "SysMonitor Preset (*.json)|*.json"
        });

        Merge("es", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — Panel de Control",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "Actualización de software — SysMonitor",
            ["MsgAlreadyRunning"] = "SysMonitor ya se está ejecutando (revisa la bandeja del sistema o el Overlay).",
            ["MsgErrorTitle"] = "SysMonitor — Error",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "Frecuencia activa del núcleo CPU (MHz / GHz)",
            ["M_GpuClock_Title"] = "Reloj núcleo {0}",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "Frecuencia del núcleo gráfico en tiempo real (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "Reloj memoria {0}",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "Frecuencia de memoria VRAM en tiempo real (MHz / GHz)",
            ["ClockUnitLabel"] = "Unidad de reloj (MHz / GHz)",
            ["BtnSavePreset"] = "Guardar...",
            ["BtnLoadPreset"] = "Cargar...",
            ["DlgSavePresetTitle"] = "Guardar plantilla de Overlay",
            ["DlgLoadPresetTitle"] = "Cargar plantilla de Overlay",
            ["DlgPresetFilter"] = "Plantilla SysMonitor (*.json)|*.json"
        });

        Merge("fr", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — Panneau de contrôle",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "Mise à jour logicielle — SysMonitor",
            ["MsgAlreadyRunning"] = "SysMonitor est déjà en cours d'exécution (vérifiez la zone de notification ou l'Overlay).",
            ["MsgErrorTitle"] = "SysMonitor — Erreur",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "Fréquence active des cœurs CPU (MHz / GHz)",
            ["M_GpuClock_Title"] = "Fréquence cœur {0}",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "Fréquence du cœur GPU en temps réel (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "Fréquence mémoire {0}",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "Fréquence de la mémoire VRAM en temps réel (MHz / GHz)",
            ["ClockUnitLabel"] = "Unité de fréquence (MHz / GHz)",
            ["BtnSavePreset"] = "Enregistrer...",
            ["BtnLoadPreset"] = "Charger...",
            ["DlgSavePresetTitle"] = "Enregistrer un modèle d'Overlay",
            ["DlgLoadPresetTitle"] = "Charger un modèle d'Overlay",
            ["DlgPresetFilter"] = "Modèle SysMonitor (*.json)|*.json"
        });

        Merge("pt", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — Painel de Controle",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "Atualização de software — SysMonitor",
            ["MsgAlreadyRunning"] = "O SysMonitor já está em execução (verifique a bandeja do sistema ou o Overlay).",
            ["MsgErrorTitle"] = "SysMonitor — Erro",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "Frequência ativa do núcleo CPU (MHz / GHz)",
            ["M_GpuClock_Title"] = "Clock núcleo {0}",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "Frequência do núcleo GPU em tempo real (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "Clock memória {0}",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "Frequência da memória VRAM em tempo real (MHz / GHz)",
            ["ClockUnitLabel"] = "Unidade de clock (MHz / GHz)",
            ["BtnSavePreset"] = "Salvar...",
            ["BtnLoadPreset"] = "Carregar...",
            ["DlgSavePresetTitle"] = "Salvar predefinição de Overlay",
            ["DlgLoadPresetTitle"] = "Carregar predefinição de Overlay",
            ["DlgPresetFilter"] = "Predefinição SysMonitor (*.json)|*.json"
        });

        Merge("de", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — Systemsteuerung",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "Software-Update — SysMonitor",
            ["MsgAlreadyRunning"] = "SysMonitor läuft bereits (Infobereich oder Overlay prüfen).",
            ["MsgErrorTitle"] = "SysMonitor — Fehler",

            ["M_CpuClock_Short"] = "CPU Takt",
            ["M_CpuClock_Desc"] = "Aktiver CPU-Kerntakt (MHz / GHz)",
            ["M_GpuClock_Title"] = "{0} Kerntakt",
            ["M_GpuClock_Short"] = "{0} Takt",
            ["M_GpuClock_Desc"] = "GPU-Kerntakt in Echtzeit (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "{0} Speichertakt",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "VRAM-Speichertakt in Echtzeit (MHz / GHz)",
            ["ClockUnitLabel"] = "Takteinheit (MHz / GHz)",
            ["BtnSavePreset"] = "Speichern...",
            ["BtnLoadPreset"] = "Laden...",
            ["DlgSavePresetTitle"] = "Overlay-Vorlage speichern",
            ["DlgLoadPresetTitle"] = "Overlay-Vorlage laden",
            ["DlgPresetFilter"] = "SysMonitor Vorlage (*.json)|*.json"
        });

        Merge("ar", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — لوحة التحكم",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "تحديث البرنامج — SysMonitor",
            ["MsgAlreadyRunning"] = "تطبيق SysMonitor قيد التشغيل بالفعل (تحقق من شريط النظام أو طبقة OSD).",
            ["MsgErrorTitle"] = "SysMonitor — خطأ",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "تردد أنوية المعالج النشطة (MHz / GHz)",
            ["M_GpuClock_Title"] = "تردد نواة {0}",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "تردد نواة البطاقة الرسومية الفوري (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "تردد ذاكرة {0}",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "تردد ذاكرة VRAM الفوري (MHz / GHz)",
            ["ClockUnitLabel"] = "وحدة التردد (MHz / GHz)",
            ["BtnSavePreset"] = "حفظ قالب...",
            ["BtnLoadPreset"] = "تحميل قالب...",
            ["DlgSavePresetTitle"] = "حفظ قالب تخطيط Overlay",
            ["DlgLoadPresetTitle"] = "تحميل قالب تخطيط Overlay",
            ["DlgPresetFilter"] = "قالب SysMonitor (*.json)|*.json"
        });

        Merge("ru", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — Панель управления",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "Обновление программы — SysMonitor",
            ["MsgAlreadyRunning"] = "SysMonitor уже запущен (проверьте системный трей или оверлей).",
            ["MsgErrorTitle"] = "SysMonitor — Ошибка",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "Текущая частота ядер ЦП (MHz / GHz)",
            ["M_GpuClock_Title"] = "Частота ядра {0}",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "Частота графического ядра в реальном времени (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "Частота памяти {0}",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "Частота видеопамяти VRAM в реальном времени (MHz / GHz)",
            ["ClockUnitLabel"] = "Единица частоты (MHz / GHz)",
            ["BtnSavePreset"] = "Сохранить...",
            ["BtnLoadPreset"] = "Загрузить...",
            ["DlgSavePresetTitle"] = "Сохранить пресет оверлея",
            ["DlgLoadPresetTitle"] = "Загрузить пресет оверлея",
            ["DlgPresetFilter"] = "Пресет SysMonitor (*.json)|*.json"
        });

        Merge("ja", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — コントロールパネル",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "ソフトウェア更新 — SysMonitor",
            ["MsgAlreadyRunning"] = "SysMonitor はすでに実行中です（システムトレイまたはオーバーレイを確認してください）。",
            ["MsgErrorTitle"] = "SysMonitor — エラー",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "アクティブな CPU コアクロック (MHz / GHz)",
            ["M_GpuClock_Title"] = "{0} コアクロック",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "リアルタイム GPU コア周波数 (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "{0} メモリクロック",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "リアルタイム VRAM 周波数 (MHz / GHz)",
            ["ClockUnitLabel"] = "クロック単位 (MHz / GHz)",
            ["BtnSavePreset"] = "保存...",
            ["BtnLoadPreset"] = "読込...",
            ["DlgSavePresetTitle"] = "オーバーレイプリセットを保存",
            ["DlgLoadPresetTitle"] = "オーバーレイプリセットを読み込む",
            ["DlgPresetFilter"] = "SysMonitor プリセット (*.json)|*.json"
        });

        Merge("ko", new Dictionary<string, string>
        {
            ["AppTitle"] = "SysMonitor",
            ["WindowTitle"] = "SysMonitor — 제어판",
            ["WidgetWindowTitle"] = "SysMonitor Overlay",
            ["UpdateWinTitleFull"] = "소프트웨어 업데이트 — SysMonitor",
            ["MsgAlreadyRunning"] = "SysMonitor가 이미 실행 중입니다 (시스템 트레이 또는 오버레이를 확인하세요).",
            ["MsgErrorTitle"] = "SysMonitor — 오류",

            ["M_CpuClock_Short"] = "CPU Clk",
            ["M_CpuClock_Desc"] = "활성 CPU 코어 클럭 속도 (MHz / GHz)",
            ["M_GpuClock_Title"] = "{0} 코어 클럭",
            ["M_GpuClock_Short"] = "{0} Clk",
            ["M_GpuClock_Desc"] = "실시간 GPU 코어 클럭 주파수 (MHz / GHz)",
            ["M_GpuMemClock_Title"] = "{0} 메모리 클럭",
            ["M_GpuMemClock_Short"] = "{0} Mem",
            ["M_GpuMemClock_Desc"] = "실시간 VRAM 메모리 클럭 주파수 (MHz / GHz)",
            ["ClockUnitLabel"] = "클럭 표시 단위 (MHz / GHz)",
            ["BtnSavePreset"] = "프리셋 저장...",
            ["BtnLoadPreset"] = "프리셋 불러오기...",
            ["DlgSavePresetTitle"] = "오버레이 프리셋 저장",
            ["DlgLoadPresetTitle"] = "오버레이 프리셋 불러오기",
            ["DlgPresetFilter"] = "SysMonitor 프리셋 (*.json)|*.json"
        });
    }
}
