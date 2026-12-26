using JacBlack.Infrastructure.Logging;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using Microsoft.Extensions.Logging;

namespace JacBlack.Infrastructure.Persistence
{
    public static class JsonStream
    {
        /// <summary>
        /// Замки на файл, а не один на процесс. Раньше здесь был единственный
        /// static object, через который проходила запись ВСЕХ 250 тысяч шардов —
        /// то есть запись была строго однопоточной, сколько бы парсеров
        /// ни работало параллельно.
        /// </summary>
        static readonly ConcurrentDictionary<string, object> _fileLocks = new();

        static object LockFor(string path) => _fileLocks.GetOrAdd(path, _ => new object());

        #region Read
        public static T Read<T>(string path)
        {
            try
            {
                var settings = new JsonSerializerSettings
                {
                    Error = (se, ev) => { ev.ErrorContext.Handled = true; }
                };

                var serializer = JsonSerializer.Create(settings);

                using (Stream file = new GZipStream(File.OpenRead(path), CompressionMode.Decompress))
                {
                    using (var sr = new StreamReader(file))
                    {
                        using (var jsonTextReader = new JsonTextReader(sr))
                        {
                            return serializer.Deserialize<T>(jsonTextReader);
                        }
                    }
                }
            }
            catch (FileNotFoundException)
            {
                // Штатная ситуация: шарда ещё нет.
                return default;
            }
            catch (DirectoryNotFoundException)
            {
                return default;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is EndOfStreamException)
            {
                // Битый или обрезанный gzip — содержимое шарда реально испорчено.
                // Раньше такой файл был неотличим от несуществующего, и данные
                // терялись молча; теперь уводим в карантин, а не переписываем
                // поверх пустым содержимым.
                Quarantine(path, ex);
                return default;
            }
            catch (Exception ex)
            {
                // Любой ДРУГОЙ сбой (кончились файловые дескрипторы, диск занят,
                // нет памяти, файл заблокирован) к содержимому шарда отношения
                // не имеет — это временная системная ошибка. Карантинить по ней
                // нельзя: это физически выбрасывает здоровые данные. 26.12.2026
                // при лимите fd 1024 так уехало в Data/corrupt 245 тыс. шардов,
                // четверть базы. Оставляем файл на месте — он прочитается при
                // следующем обращении, когда ресурс освободится.
                JacBlackLog.Swallowed(JacBlackLogCategories.Fdb,
                    $"временный сбой чтения шарда {Path.GetFileName(path)}: {ex.GetType().Name} — {ex.Message}; оставляем на месте", ex);
                return default;
            }
        }

        static void Quarantine(string path, Exception ex)
        {
            try
            {
                JacBlackLog.Error(JacBlackLogCategories.Fdb,
                    $"шард повреждён, уводим в карантин: {path} — {ex.GetType().Name}: {ex.Message}");

                string dir = Path.Combine("Data", "corrupt");
                Directory.CreateDirectory(dir);

                string dest = Path.Combine(dir, Path.GetFileName(path) + "." + DateTime.UtcNow.Ticks);
                if (File.Exists(path))
                    File.Move(path, dest, overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException || moveEx is UnauthorizedAccessException)
            {
                // Битый шард не удалось увести в карантин — он останется на месте
                // и будет падать при каждом чтении, каждый раз заново.
                JacBlackLog.Swallowed(JacBlackLogCategories.Fdb,
                    $"битый шард {Path.GetFileName(path)} не увёлся в карантин", moveEx);
            }
        }
        #endregion

        #region Write
        public static void Write(string path, object db)
        {
            lock (LockFor(path))
            {
                string tempPath = path + ".tmp";

                try
                {
                    var serializer = JsonSerializer.Create();

                    using (var sw = new StreamWriter(new GZipStream(File.Create(tempPath), CompressionMode.Compress)))
                    {
                        using (var jsonTextWriter = new JsonTextWriter(sw))
                        {
                            serializer.Serialize(jsonTextWriter, db);
                        }
                    }

                    if (File.Exists(path))
                        File.Replace(tempPath, path, null);
                    else
                        File.Move(tempPath, path);
                }
                catch (Exception ex)
                {
                    // Раньше сбой записи проглатывался целиком — потеря данных
                    // выглядела как обычная работа.
                    JacBlackLog.Error(JacBlackLogCategories.Fdb,
                        $"не удалось записать шард {path} — {ex.GetType().Name}: {ex.Message}");

                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch (IOException cleanupEx)
                    {
                        // Временный файл останется мусором рядом с шардом.
                        // Debug: о самом сбое записи уже сказано строкой выше.
                        JacBlackLog.Swallowed(JacBlackLogCategories.Fdb,
                            $"не удалился временный файл {Path.GetFileName(tempPath)}", cleanupEx, LogLevel.Debug);
                    }
                }
            }
        }
        #endregion
    }
}
