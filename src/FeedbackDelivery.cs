using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace QuotaTrayApp
{
    internal sealed class FeedbackDelivery : IDisposable
    {
        internal const int BodyLimit = 16384;
        const int IdSize = 16, OutLimit = 64, SignatureSize = 384;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        static readonly byte[] Domain = Encoding.ASCII.GetBytes("QuotaFeedback/v1/");
        readonly object gate = new object();
        readonly Stopwatch submitted = new Stopwatch();
        readonly string queue;
        readonly Uri endpoint;
        readonly byte[] modulus;
        volatile bool stopped;
        bool pending;
        Thread sender;
        HttpWebRequest active;
        internal Action<string,bool,string,long> RecordEvent;

        // Retain only the status category and the requested delay. Neither the
        // server's response body nor the endpoint belongs in the event journal.
        internal sealed class HttpFailure : Exception
        {
            internal readonly bool RateLimited;
            internal readonly long WaitMilliseconds;

            internal HttpFailure(int status, string after, DateTime utcNow)
            {
                RateLimited = status == 429;
                int seconds;
                DateTime date;
                after = (after ?? "").Trim();
                if (Int32.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
                    WaitMilliseconds = (long)seconds * 1000;
                else if (DateTime.TryParseExact(after, "r", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date))
                    WaitMilliseconds = Math.Max(0L, (long)Math.Ceiling((date - utcNow).TotalMilliseconds));
                else if (RateLimited) WaitMilliseconds = 60000;
            }
        }

        // Keep this transport usable without the tray assembly. Never pass the report,
        // a path, the endpoint, or the text of an exception to the journal.
        void Report(string operation, Exception error, Stopwatch timer)
        {
            var record = RecordEvent;
            if (record == null) return;
            try
            {
                var network = error as WebException;
                var http = error as HttpFailure;
                string code = http != null ? (http.RateLimited ? "rate_limited" : "server_error") :
                    network != null ? (network.Status == WebExceptionStatus.Timeout ? "timeout" :
                    network.Status == WebExceptionStatus.ProtocolError ? "server_error" : "network_unavailable") :
                    error is InvalidDataException || error is CryptographicException ? "verification_failed" :
                    error is InvalidOperationException ? "busy" :
                    error is ArgumentException ? "invalid_report" :
                    operation == "send" || operation == "retry" ? "delivery_failed" : "storage_error";
                record(operation, error == null, error == null ? null : code, timer.ElapsedMilliseconds);
            }
            catch (Exception) { } // Diagnostics must not affect delivery or retry.
        }

        // Both fields come from the build, never from a downloaded or adjacent config.
        internal FeedbackDelivery(string root)
        {
            try
            {
                using (Stream data = Assembly.GetExecutingAssembly().GetManifestResourceStream("feedback-public.txt"))
                {
                    if (data == null) return;
                    using (var reader = new StreamReader(data, Utf8))
                    {
                        string host = reader.ReadLine();
                        byte[] key = Convert.FromBase64String(reader.ReadLine());
                        if (key.Length != SignatureSize || !Regex.IsMatch(host, @"\A[a-z0-9-]+\.[a-z0-9-]+\.ts\.net\z")) return;
                        modulus = key;
                        endpoint = new Uri("https://" + host + ":8443/quota-feedback/v1");
                        queue = Folder(root,key);
                    }
                }
            }
            catch (Exception) { endpoint = null; }
        }

#if FEEDBACK_DELIVERY_TESTS
        internal FeedbackDelivery(string root, int port, byte[] key)
        {
            endpoint = new Uri("http://127.0.0.1:" + port + "/quota-feedback/v1");
            modulus = key;
            queue = Folder(root,key);
        }
        // Test transport only. A non-HTTP URI also prevents network access if
        // a test forgets to install its in-memory receiver.
        internal FeedbackDelivery(string root, byte[] key, Func<byte[],byte[]> exchange)
        {
            if (exchange == null) throw new ArgumentNullException("exchange");
            endpoint = new Uri("urn:quota-feedback:in-memory");
            modulus = key;
            queue = Folder(root,key);
            inMemoryPost = exchange;
        }
        readonly Func<byte[],byte[]> inMemoryPost;
        internal volatile Exception LastError;
        internal bool LoseReceipt;
#endif

        // Never redirect queued reports to a newly configured recipient.
        static string Folder(string root, byte[] key)
        {
            // A 128-bit key identifier leaves room for the full record digest on legacy MAX_PATH.
            return Path.Combine(root,"feedback-queue",Name(Hash(key)).Substring(0,32));
        }
        internal bool CanSubmit { get { return !stopped && endpoint != null; } }

        internal void Enqueue(string body)
        {
            var timer = Stopwatch.StartNew();
            try { EnqueueCore(body, timer); }
            catch (Exception error) { Report("enqueue", error, timer); throw; }
        }

        void EnqueueCore(string body, Stopwatch timer)
        {
            if (!CanSubmit) throw new InvalidOperationException();
            if (String.IsNullOrWhiteSpace(body) || body.Length > BodyLimit || Utf8.GetByteCount(body) > BodyLimit ||
                Regex.IsMatch(body, @"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f\u202a-\u202e\u2066-\u2069]"))
                throw new ArgumentException("body");
            lock (gate)
            {
                if (stopped) throw new ObjectDisposedException("FeedbackDelivery");
                if (submitted.IsRunning && submitted.ElapsedMilliseconds < 1000) throw new InvalidOperationException();
                byte[] record = Join(RandomBytes(IdSize), Utf8.GetBytes(body));
                string parent = Path.GetDirectoryName(queue);
                string root = Path.GetDirectoryName(parent);
                Directory.CreateDirectory(root);
                CheckDirectory(root);
                Directory.CreateDirectory(parent);
                Store(queue,Name(Hash(record)) + ".pending",record,OutLimit);
                submitted.Restart();
                Report("enqueue", null, timer);
                pending = true;
                Monitor.PulseAll(gate);
            }
        }

        static byte[] Hash(byte[] bytes) { using (var h = SHA256.Create()) return h.ComputeHash(bytes); }
        static byte[] Join(params byte[][] parts)
        {
            using (var stream = new MemoryStream())
            {
                foreach (byte[] part in parts) stream.Write(part,0,part.Length);
                return stream.ToArray();
            }
        }
        static byte[] RandomBytes(int size)
        {
            byte[] b = new byte[size];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return b;
        }

        static string Name(byte[] digest) { return BitConverter.ToString(digest).Replace("-", ""); }

        static bool Equal(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; ++i) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static void CheckDirectory(string path)
        {
            if (path.Length < 3 || path[1] != ':' || path[2] != '\\')
                throw new IOException("Local directory required");
            for (DirectoryInfo d = new DirectoryInfo(path); d != null; d = d.Parent)
                if (!d.Exists || (d.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Invalid feedback directory");
        }

        static byte[] ReadFile(string path, int limit)
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("Invalid feedback file");
            using (FileStream file = File.OpenRead(path))
            {
                if (file.Length > limit) throw new InvalidDataException();
                byte[] bytes = new byte[(int)file.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int n = file.Read(bytes, offset, bytes.Length - offset);
                    if (n == 0) throw new EndOfStreamException();
                    offset += n;
                }
                return bytes;
            }
        }

        // Single writer per folder. Neither user text nor remote filenames enter any path.
        static void Store(string directory, string name, byte[] data, int limit)
        {
            CheckDirectory(Path.GetDirectoryName(directory));
            Directory.CreateDirectory(directory);
            CheckDirectory(directory);
            string final = Path.Combine(directory, name);
            if (File.Exists(final))
            {
                if (!Equal(data, ReadFile(final, data.Length))) throw new InvalidDataException();
                return; // Exact retry, including when the directory has since filled up.
            }
            int count = 0;
            foreach (string item in Directory.EnumerateFileSystemEntries(directory))
                if (++count >= limit) throw new IOException("Feedback storage full");
            string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream) { stream.Write(data, 0, data.Length); stream.Flush(true); }
                File.Move(temp, final);
            }
            catch { File.Delete(temp); throw; }
        }

        internal void Start()
        {
            lock (gate)
            {
                if (!CanSubmit || sender != null) return;
                sender = new Thread(SendLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
                sender.Start();
            }
        }

        public void Dispose()
        {
            HttpWebRequest cancel;
            lock (gate)
            {
                stopped = true;
                cancel = active;
                Monitor.PulseAll(gate);
            }
            if (cancel != null) cancel.Abort();
            if (sender != null) sender.Join(500);
        }

        // Wake an idle sender on enqueue, but never bypass the network rate limits.
        void Pause(long ms, bool idle)
        {
            lock (gate)
            {
                Stopwatch timer = Stopwatch.StartNew();
                while (!stopped && !(idle && pending) && timer.ElapsedMilliseconds < ms)
                    Monitor.Wait(gate, (int)Math.Min(Int32.MaxValue, Math.Max(1L, ms - timer.ElapsedMilliseconds)));
                if (idle) pending = false;
            }
        }

        static bool ReceiptFolderExists(string path)
        {
            string directory = Path.GetDirectoryName(path);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Invalid feedback directory");
            if ((attributes & FileAttributes.Directory) == 0) return false;
            CheckDirectory(directory);
            return true;
        }

        // A locked .pending file may remain after delivery. Persist just the
        // four proof bytes and the signed stage-2 receipt, scoped to this recipient.
        // Revalidate it against the actual record before trusting it after a restart.
        byte[] ReadReceipt(string path, byte[] record)
        {
            byte[] saved;
            try
            {
                if (!ReceiptFolderExists(path)) return null;
                saved = ReadFile(path, 4 + SignatureSize);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            if (saved.Length != 4 + SignatureSize) throw new InvalidDataException();
            byte[] counter = new byte[4], signature = new byte[SignatureSize];
            Buffer.BlockCopy(saved, 0, counter, 0, 4);
            Buffer.BlockCopy(saved, 4, signature, 0, SignatureSize);
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp = false;
                rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = new byte[]{1,0,1} });
                Verify(rsa, 2, Join(Hash(record), counter), signature);
            }
            return saved;
        }

        void Cleanup(string path, byte[] record, string marker, byte[] receipt, bool saved,
            Dictionary<string,byte[]> unsaved, Stopwatch timer)
        {
            try
            {
                CheckDirectory(queue);
                if (!Equal(record, ReadFile(path, record.Length))) throw new InvalidDataException();
                File.Delete(path);
            }
            catch (Exception error)
            {
                if (!saved)
                {
                    // A separate folder leaves all 64 outbox slots available.
                    try
                    {
                        Store(Path.GetDirectoryName(marker), Path.GetFileName(marker), receipt, OutLimit);
                        unsaved.Remove(path);
                    }
                    catch (Exception storage)
                    {
                        // If even the receipt cannot be written, still avoid a
                        // second delivery while this process can retry cleanup.
                        unsaved[path] = receipt;
                        Report("queue", storage, timer);
                    }
                }
                Report("queue", error, timer);
                return;
            }
            unsaved.Remove(path);
            try
            {
                if (!ReceiptFolderExists(marker) || !File.Exists(marker)) return;
                if ((File.GetAttributes(marker) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0)
                    File.Delete(marker);
            }
            catch (Exception error) { Report("queue", error, timer); }
        }

        void SendLoop()
        {
            var unsaved = new Dictionary<string,byte[]>(StringComparer.Ordinal);
            int retry = 2000;
            bool retrying = false;
            while (!stopped)
            {
                var timer = Stopwatch.StartNew();
                string operation = "queue";
                try
                {
                    if (Directory.Exists(queue))
                    {
                        CheckDirectory(queue);
                        int scanned = 0;
                        foreach (string path in Directory.EnumerateFiles(queue,"*.pending"))
                        {
                            if (stopped || ++scanned > OutLimit) break;
                            string marker = Path.Combine(queue + ".ack", Path.GetFileNameWithoutExtension(path) + ".ack");
                            byte[] record, receipt;
                            bool saved = false;
                            try
                            {
                                record = ReadFile(path, IdSize + BodyLimit);
                                if (record.Length <= IdSize || Path.GetFileName(path) != Name(Hash(record)) + ".pending")
                                    throw new InvalidDataException();
                                if (!unsaved.TryGetValue(path, out receipt))
                                {
                                    try
                                    {
                                        receipt = ReadReceipt(marker, record);
                                        saved = receipt != null;
                                    }
                                    catch (InvalidDataException error)
                                    {
                                        // A damaged or mismatched saved receipt is
                                        // not proof of delivery. Retry the same ID.
                                        Report("queue", error, timer);
                                        receipt = null;
                                    }
                                }
                            }
                            catch (CryptographicException e) { Report("queue", e, timer); continue; }
                            catch (InvalidDataException e) { Report("queue", e, timer); continue; }
                            catch (IOException e) { Report("queue", e, timer); continue; }
                            catch (UnauthorizedAccessException e) { Report("queue", e, timer); continue; }
                            bool sending = receipt == null;
                            if (sending)
                            {
                                operation = retrying ? "retry" : "send";
                                timer.Restart();
                                receipt = Send(record);
                                Report(operation, null, timer);
                                retrying = false;
                                retry = 2000;
                            }
                            operation = "queue";
                            timer.Restart();
                            Cleanup(path, record, marker, receipt, saved, unsaved, timer);
                            if (sending) Pause(1000,false);
                            timer.Restart();
                        }
                    }
                    Pause(30000,true);
                }
                catch (Exception error)
                {
                    if (stopped || error is ThreadAbortException) return;
                    if (operation != "queue") retrying = true;
                    Report(operation, error, timer);
#if FEEDBACK_DELIVERY_TESTS
                    LastError = error;
#endif
                    var http = error as HttpFailure;
                    Pause(http == null ? retry : Math.Max(retry, http.WaitMilliseconds), false);
                    retry = Math.Min(60000,retry * 2);
                }
            }
        }

        byte[] Send(byte[] record)
        {
            // The randomized ID prevents identical text from producing a stable public hash.
            // A small fixed cost per submission discourages bulk posts. No UI-thread work.
            byte[] hash = Hash(record), proof = Join(hash,RandomBytes(4));
            using (var sha = SHA256.Create())
            {
                for (int i = 0; ; i++)
                {
                    if (stopped || i >= 1000000) throw new OperationCanceledException();
                    byte[] digest = sha.ComputeHash(proof);
                    if (digest[0] == 0 && digest[1] < 2) break;
                    for (int pos = 32; pos < proof.Length; pos++) if (++proof[pos] != 0) break;
                }
            }
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp = false;
                rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = new byte[]{1,0,1} });
                // Require proof of receiver identity before disclosing any text.
                Verify(rsa, 1, proof, Post(Join(new byte[]{1},proof)));
                byte[] head = new byte[]{2,proof[32],proof[33],proof[34],proof[35]};
                byte[] signature = Post(Join(head,record));
                Verify(rsa, 2, proof, signature);
#if FEEDBACK_DELIVERY_TESTS
                if (LoseReceipt) throw new IOException("simulated missing receipt");
#endif
                return Join(new byte[] { proof[32], proof[33], proof[34], proof[35] }, signature);
            }
        }

        static void Verify(RSACryptoServiceProvider rsa, byte stage, byte[] proof, byte[] signature)
        {
            if (!rsa.VerifyData(Join(Domain,new byte[]{stage},proof), CryptoConfig.MapNameToOID("SHA256"),signature))
                throw new InvalidDataException();
        }

        byte[] Post(byte[] frame)
        {
            try
            {
#if FEEDBACK_DELIVERY_TESTS
                if (inMemoryPost != null) return inMemoryPost(frame);
#endif
                return PostHttp(frame);
            }
            catch (WebException e)
            {
                using (var response = e.Response)
                {
                    var http = response as HttpWebResponse;
                    if (http == null) throw;
                    throw new HttpFailure((int)http.StatusCode, http.Headers["Retry-After"], DateTime.UtcNow);
                }
            }
        }

        byte[] PostHttp(byte[] frame)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            var request = (HttpWebRequest)WebRequest.Create(endpoint);
            request.Method = "POST";
            request.ContentType = "application/octet-stream";
            request.ContentLength = frame.Length;
            request.Timeout = request.ReadWriteTimeout = 12000;
            request.MaximumResponseHeadersLength = 8;
            request.AllowAutoRedirect = request.KeepAlive = request.UseDefaultCredentials = false;
            request.ServicePoint.Expect100Continue = false;
            if (endpoint.IsLoopback) request.Proxy = null;
            lock (gate)
            {
                if (stopped) throw new OperationCanceledException();
                active = request;
            }
            try
            {
                using (Stream output = request.GetRequestStream()) output.Write(frame,0,frame.Length);
                using (var response = (HttpWebResponse)request.GetResponse())
                using (Stream input = response.GetResponseStream())
                {
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength != SignatureSize)
                        throw new InvalidDataException();
                    byte[] signature = new byte[SignatureSize];
                    for (int n = 0; n < signature.Length; )
                    {
                        int read = input.Read(signature,n,signature.Length-n);
                        if (read == 0) throw new EndOfStreamException();
                        n += read;
                    }
                    return signature;
                }
            }
            finally { lock (gate) active = null; }
        }
    }
}
