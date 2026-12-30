namespace RolloutBay.Application.Localization;

/// <summary>Names of filter options and categories for the screen. The stored value is Turkish and never changes, because saved files use it.</summary>
public static class FilterLabels
{
    public static string Display(string value, bool isTurkish) => isTurkish
        ? value switch
        {
            "Belge, PDF & Tarayıcı" => "Belge, PDF & Tarama",
            "Tarayıcılar" => "Web Tarayıcıları",
            "Oyun" => "Oyunlar",
            "Diğer" => "Diğer Yazılımlar",
            _ => value
        }
        : value switch
        {
            "Tümü" => "All",
            "Tüm Kategoriler" => "All categories",
            "Tüm Lisanslar" => "All licenses",
            "Ücretsiz (Açık Kaynak)" => "Free (open source)",
            "Ücretsiz" => "Free",
            "Ücretli / Kurumsal Lisans" => "Paid / business license",
            "Ağ & Güvenlik" => "Network & security",
            "Ağ, VPN & Uzak Bağlantı" => "Network, VPN & remote access",
            "Arşivleme & Dosya" => "Archives & files",
            "BT & Altyapı" => "IT & infrastructure",
            "Arşivleme & Yardımcı" => "Archives & utilities",
            "Belge, PDF & Tarayıcı" => "Documents, PDF & scanning",
            "Bulut & Yedekleme" => "Cloud & backup",
            "CAD, Tasarım & Mühendislik" => "CAD, design & engineering",
            "Diğer" => "Other",
            "Finans & Muhasebe" => "Finance & accounting",
            "Geliştirme & Veri" => "Development & data",
            "Genel" => "General",
            "Güvenlik & Şifre Yönetimi" => "Security & passwords",
            "İletişim & Toplantı" => "Chat & meetings",
            "İşletme, Muhasebe & Proje" => "Business, accounting & projects",
            "Manuel Yazılımlar" => "Added by hand",
            "Medya & Ekran Görüntüsü" => "Media & screenshots",
            "Ofis & İdari" => "Office & administration",
            "Ofis & Üretkenlik" => "Office & productivity",
            "Operasyon & Depo" => "Operations & warehouse",
            "Oyun" => "Games",
            "PDF & Belge" => "PDF & documents",
            "Sistem Bileşenleri" => "System components",
            "Sistem Çalışma Zamanı" => "System runtimes",
            "Tarayıcı" => "Browser",
            "Tarayıcılar" => "Browsers",
            "Turizm, Otelcilik & Çağrı Merkezi" => "Travel, hotels & call centres",
            "Yerel Yazılımlar" => "Local software",
            "Yardımcı Araçlar" => "Utilities",
            _ => value
        };
}
