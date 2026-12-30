namespace JacBlack.Models
{
    public class Evercache
    {
        public bool enable { get; set; }

        public int validHour { get; set; }

        // Кеш результатов поиска по title (5 мин), НЕЗАВИСИМО от validHour.
        // validHour=0 включал кеш результатов, но заодно снимал обрезку maxreadfile
        // (читались все шарды) — связка двух разных вещей в одной настройке. Этот
        // флаг включает только кеш результатов, не меняя режим чтения шардов.
        public bool cacheResults { get; set; }

        public int maxOpenWriteTask { get; set; }

        public int dropCacheTake { get; set; }
    }
}
