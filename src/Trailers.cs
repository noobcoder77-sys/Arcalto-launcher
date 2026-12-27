using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml.Linq;

namespace Arcalto
{
    // Baja el tráiler oficial de cada juego desde Steam o, si no está allí, desde la tienda de Epic.
    static class Trailers
    {
        static Trailers()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            ServicePointManager.DefaultConnectionLimit = 8;
        }

        // Devuelve false si ninguna tienda tiene tráiler de ese juego.
        public static bool Download(Game g, Action<int> percent, CancellationToken stop)
        {
            var target = Art.MediaPath(g, ".mp4");
            var url = SteamVideo(g, stop) ?? EpicVideo(g.Name, stop);
            if (url == null) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            var part = target + ".part";
            using (var file = File.Create(part))
            {
                if (url.Contains(".m3u8")) FromHls(url, file, percent, stop);
                else if (url.Contains(".mpd")) FromDash(url, file, percent, stop);
                else { var all = Get(url, percent, stop); file.Write(all, 0, all.Length); }
            }
            File.Delete(target);
            File.Move(part, target);
            return true;
        }

        static string SteamVideo(Game g, CancellationToken stop)
        {
            var id = g.Id.StartsWith("steam:") ? g.Id.Substring(6) : null;
            if (id == null)
            {
                var found = Json(Get("https://store.steampowered.com/api/storesearch/?cc=us&l=english&term=" + Uri.EscapeDataString(g.Name), null, stop));
                foreach (Dictionary<string, object> item in (System.Collections.IEnumerable)found["items"])
                    if (Plain((string)item["name"]) == Plain(g.Name)) { id = item["id"].ToString(); break; }
                if (id == null) return null;
            }
            return SteamMovie(id, true, stop);
        }

        static string SteamMovie(string id, bool demo, CancellationToken stop)
        {
            var app = (Dictionary<string, object>)Json(Get("https://store.steampowered.com/api/appdetails?appids=" + id, null, stop))[id];
            object data, movies, video, full;
            if (!app.TryGetValue("data", out data) || !(data is Dictionary<string, object>)) return null;
            var about = (Dictionary<string, object>)data;
            // Las demos suelen tener el tráiler en la ficha del juego completo.
            if (!about.TryGetValue("movies", out movies))
                return demo && about.TryGetValue("fullgame", out full) && full is Dictionary<string, object> ? SteamMovie(((Dictionary<string, object>)full)["appid"].ToString(), false, stop) : null;
            foreach (Dictionary<string, object> movie in (System.Collections.IEnumerable)movies)
                if (movie.TryGetValue("hls_h264", out video)) return (string)video;
            return null;
        }

        static string EpicVideo(string name, CancellationToken stop)
        {
            string page;
            try { page = Encoding.UTF8.GetString(Get("https://store-content-ipv4.ak.epicgames.com/api/en-US/content/products/" + Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-'), null, stop)); }
            catch (WebException e)
            {
                var answer = e.Response as HttpWebResponse;
                if (answer != null && answer.StatusCode == HttpStatusCode.NotFound) return null;
                throw;
            }
            // Las direcciones van dentro de un JSON metido en otro JSON.
            var m = Regex.Match(page, @"https:[^""\\ ]+/output\.mp4|video-fmp4.*?(https:[^""\\ ]+\.mpd)", RegexOptions.Singleline);
            return !m.Success ? null : m.Groups[1].Success ? m.Groups[1].Value : m.Value;
        }

        static string Plain(string name) { return Regex.Replace(name, "[™®©]", "").Trim().ToLowerInvariant(); }
        static Dictionary<string, object> Json(byte[] text) { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(text)); }

        static void FromHls(string master, Stream file, Action<int> percent, CancellationToken stop)
        {
            var text = Encoding.UTF8.GetString(Get(master, null, stop));
            var video = Best(text);
            if (video == null) throw new InvalidDataException("El tráiler no tiene una calidad compatible.");
            var audio = Regex.Match(text, "TYPE=AUDIO[^\\n]*URI=\"([^\"]+)\"").Groups[1].Value;
            var v = Pieces(new Uri(new Uri(master), video), stop);
            var a = audio == "" ? new List<Uri>() : Pieces(new Uri(new Uri(master), audio), stop);

            var all = v.Concat(a).ToList();
            var data = new byte[all.Count][];
            int done = 0;
            try
            {
                Parallel.For(0, all.Count, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = stop }, i =>
                {
                    data[i] = Get(all[i].AbsoluteUri, null, stop);
                    percent(Interlocked.Increment(ref done) * 100 / all.Count);
                });
            }
            catch (AggregateException e) { stop.ThrowIfCancellationRequested(); throw e.InnerException; }
            Mp4.Join(data.Take(v.Count).ToList(), data.Skip(v.Count).ToList(), file);
        }

        // La mejor calidad hasta 1080p.
        public static string Best(string master)
        {
            return Regex.Matches(master, @"#EXT-X-STREAM-INF:[^\n]*RESOLUTION=\d+x(\d+)[^\n]*\n([^#\s]+)").Cast<Match>()
                .Where(m => int.Parse(m.Groups[1].Value) <= 1080).OrderByDescending(m => int.Parse(m.Groups[1].Value)).Select(m => m.Groups[2].Value).FirstOrDefault();
        }

        static List<Uri> Pieces(Uri list, CancellationToken stop)
        {
            var text = Encoding.UTF8.GetString(Get(list.AbsoluteUri, null, stop));
            return new[] { Regex.Match(text, "#EXT-X-MAP:URI=\"([^\"]+)\"").Groups[1].Value }
                .Concat(text.Split('\n').Select(l => l.Trim()).Where(l => l != "" && l[0] != '#')).Select(p => new Uri(list, p)).ToList();
        }

        static void FromDash(string manifest, Stream file, Action<int> percent, CancellationToken stop)
        {
            var doc = XDocument.Parse(Encoding.UTF8.GetString(Get(manifest, null, stop)).TrimStart('\uFEFF'));
            var all = doc.Descendants().Where(x => x.Name.LocalName == "Representation").ToList();
            Func<XElement, string> address = x => new Uri(new Uri(manifest), x.Elements().First(e => e.Name.LocalName == "BaseURL").Value).AbsoluteUri;
            var video = all.Where(x => (string)x.Attribute("mimeType") == "video/mp4" && (int)x.Attribute("height") <= 1080).OrderByDescending(x => (int)x.Attribute("height")).First();
            var audio = all.FirstOrDefault(x => (string)x.Attribute("mimeType") == "audio/mp4");
            var sound = audio == null ? new byte[0][] : new[] { Get(address(audio), null, stop) };
            Mp4.Join(new[] { Get(address(video), percent, stop) }, sound, file);
        }

        static byte[] Get(string url, Action<int> percent, CancellationToken stop)
        {
            var host = new Uri(url);
            if (host.Scheme != "https" || !Regex.IsMatch(host.Host, @"(^|\.)(steampowered\.com|steamstatic\.com|epicgames\.com)$")) throw new InvalidDataException("Dirección inesperada: " + host.Host);
            for (int attempt = 1; ; attempt++)
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    var ask = (HttpWebRequest)WebRequest.Create(url);
                    ask.Timeout = ask.ReadWriteTimeout = 20000;
                    ask.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    using (var answer = ask.GetResponse())
                    using (var from = answer.GetResponseStream())
                    using (var to = new MemoryStream())
                    {
                        var chunk = new byte[65536]; int n, last = -1;
                        while ((n = from.Read(chunk, 0, chunk.Length)) > 0)
                        {
                            stop.ThrowIfCancellationRequested();
                            to.Write(chunk, 0, n);
                            int now = answer.ContentLength > 0 ? (int)(to.Length * 100 / answer.ContentLength) : 0;
                            if (percent != null && now != last) percent(last = now);
                        }
                        if (answer.ContentLength > 0 && to.Length < answer.ContentLength) throw new IOException("Descarga incompleta.");
                        return to.ToArray();
                    }
                }
                catch (Exception e)
                {
                    var web = e as WebException;
                    // Un 404 no se arregla repitiendo.
                    if (attempt == 3 || !(web != null && web.Status != WebExceptionStatus.ProtocolError || e is IOException)) throw;
                    Thread.Sleep(800 * attempt);
                }
            }
        }
    }

    // Une una pista de vídeo y otra de audio, ambas en MP4 fragmentado, sin recomprimir.
    static class Mp4
    {
        class Box { public string Type; public int Start, End; }
        class Fragment { public byte[] Data; public int Start, Length; public double Time; }

        static int I(byte[] b, int at) { return b[at] << 24 | b[at + 1] << 16 | b[at + 2] << 8 | b[at + 3]; }
        static void Put(byte[] b, int at, int v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }

        static List<Box> Inside(byte[] b, int start, int end)
        {
            var list = new List<Box>();
            while (start + 8 <= end)
            {
                int size = I(b, start);
                if (size < 8 || size > end - start) throw new InvalidDataException("Trozo de vídeo no válido.");
                list.Add(new Box { Type = Encoding.ASCII.GetString(b, start + 4, 4), Start = start, End = start + size });
                start += size;
            }
            return list;
        }

        static Box Find(byte[] b, int start, int end, string path)
        {
            Box box = null;
            foreach (var type in path.Split('/'))
            {
                box = Inside(b, start, end).FirstOrDefault(x => x.Type == type);
                if (box == null) throw new InvalidDataException("Al vídeo le falta «" + path + "».");
                start = box.Start + 8; end = box.End;
            }
            return box;
        }

        static byte[] Cut(byte[] b, Box x) { var r = new byte[x.End - x.Start]; Buffer.BlockCopy(b, x.Start, r, 0, r.Length); return r; }
        static byte[] Wrap(string type, params byte[][] parts)
        {
            var r = new byte[8 + parts.Sum(p => p.Length)];
            Put(r, 0, r.Length); Encoding.ASCII.GetBytes(type, 0, 4, r, 4);
            int at = 8;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, at, p.Length); at += p.Length; }
            return r;
        }

        // Prepara una pista con su número nuevo y devuelve sus trozos con el segundo en que empiezan.
        static List<Fragment> Track(IList<byte[]> parts, int id, out byte[] trak, out byte[] trex)
        {
            var head = parts[0];
            trak = Cut(head, Find(head, 0, head.Length, "moov/trak"));
            trex = Cut(head, Find(head, 0, head.Length, "moov/mvex/trex"));
            Put(trex, 12, id);
            var tkhd = Find(trak, 8, trak.Length, "tkhd");
            Put(trak, tkhd.Start + (trak[tkhd.Start + 8] == 1 ? 28 : 20), id);
            var mdhd = Find(trak, 8, trak.Length, "mdia/mdhd");
            double scale = I(trak, mdhd.Start + (trak[mdhd.Start + 8] == 1 ? 28 : 20));

            var list = new List<Fragment>();
            foreach (var b in parts)
            {
                var boxes = Inside(b, 0, b.Length);
                for (int i = 0; i + 1 < boxes.Count; i++)
                {
                    if (boxes[i].Type != "moof" || boxes[i + 1].Type != "mdat") continue;
                    var tfhd = Find(b, boxes[i].Start + 8, boxes[i].End, "traf/tfhd");
                    // Con posiciones absolutas no se podría mover el trozo.
                    if ((b[tfhd.Start + 11] & 1) != 0) throw new InvalidDataException("Formato de vídeo no compatible.");
                    Put(b, tfhd.Start + 12, id);
                    var tfdt = Find(b, boxes[i].Start + 8, boxes[i].End, "traf/tfdt");
                    double time = b[tfdt.Start + 8] == 1 ? (uint)I(b, tfdt.Start + 12) * 4294967296.0 + (uint)I(b, tfdt.Start + 16) : (uint)I(b, tfdt.Start + 12);
                    list.Add(new Fragment { Data = b, Start = boxes[i].Start, Length = boxes[i + 1].End - boxes[i].Start, Time = time / scale });
                }
            }
            if (list.Count == 0) throw new InvalidDataException("El vídeo llegó vacío.");
            return list;
        }

        public static void Join(IList<byte[]> video, IList<byte[]> audio, Stream file)
        {
            byte[] vTrak, vTrex, aTrak = new byte[0], aTrex = new byte[0];
            var all = Track(video, 1, out vTrak, out vTrex);
            if (audio.Count > 0) all.AddRange(Track(audio, 2, out aTrak, out aTrex));
            var head = video[0];
            var mvhd = Cut(head, Find(head, 0, head.Length, "moov/mvhd"));
            foreach (var part in new[] { Cut(head, Find(head, 0, head.Length, "ftyp")), Wrap("moov", mvhd, vTrak, aTrak, Wrap("mvex", vTrex, aTrex)) }) file.Write(part, 0, part.Length);
            int number = 1;
            foreach (var f in all.OrderBy(f => f.Time))
            {
                Put(f.Data, Find(f.Data, f.Start + 8, f.Start + I(f.Data, f.Start), "mfhd").Start + 12, number++);
                file.Write(f.Data, f.Start, f.Length);
            }
        }
    }
}
