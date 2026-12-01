// Better Streaming Assets - Thread-safe, stateless POSIX pread Stream for OpenHarmony

#if (UNITY_OPENHARMONY && !UNITY_EDITOR) || BSA_POSIX_TESTS
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Better.StreamingAssets
{
    internal static class PosixFileInterop
    {
#if UNITY_OPENHARMONY && !UNITY_EDITOR
        [DllImport("__Internal", EntryPoint = "BSA_PosixPread")]
        private static extern long InternalPread(int fd, IntPtr buf, long count, long offset);

        [DllImport("__Internal", EntryPoint = "BSA_PosixDup")]
        private static extern int InternalDup(int fd);

        [DllImport("__Internal", EntryPoint = "BSA_PosixClose")]
        private static extern int InternalClose(int fd);

        [DllImport("__Internal", EntryPoint = "BSA_PosixGetRegularFileInfo")]
        private static extern long InternalGetRegularFileInfo(int fd, out ulong dev, out ulong ino);

        [DllImport("__Internal", EntryPoint = "BSA_PosixReadLink")]
        private static extern int InternalReadLink([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buf, int bufSize);

        private const string FallbackLibc = "libc";
#else
        private const string FallbackLibc = "libc";
#endif

        [DllImport(FallbackLibc, EntryPoint = "pread", SetLastError = true)]
        private static extern IntPtr LibcPread(int fd, IntPtr buf, UIntPtr count, long offset);

        [DllImport(FallbackLibc, EntryPoint = "dup", SetLastError = true)]
        private static extern int LibcDup(int fd);

        [DllImport(FallbackLibc, EntryPoint = "close", SetLastError = true)]
        private static extern int LibcClose(int fd);

        [DllImport(FallbackLibc, EntryPoint = "readlink", SetLastError = true)]
        private static extern IntPtr LibcReadLink(byte[] pathUtf8NullTerminated, byte[] buf, UIntPtr bufsiz);

#if UNITY_OPENHARMONY && !UNITY_EDITOR
        private static bool s_useFallbackLibc;
#endif

        public static long Pread(int fd, byte[] buffer, int bufferOffset, int count, long fileOffset)
        {
            if (count == 0)
                return 0;

            GCHandle handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                IntPtr ptr = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, bufferOffset);
#if UNITY_OPENHARMONY && !UNITY_EDITOR
                if (!s_useFallbackLibc)
                {
                    try
                    {
                        return InternalPread(fd, ptr, count, fileOffset);
                    }
                    catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException)
                    {
                        s_useFallbackLibc = true;
                    }
                }
#endif
                return LibcPread(fd, ptr, (UIntPtr)count, fileOffset).ToInt64();
            }
            finally
            {
                handle.Free();
            }
        }

        public static int Dup(int fd)
        {
#if UNITY_OPENHARMONY && !UNITY_EDITOR
            if (!s_useFallbackLibc)
            {
                try
                {
                    return InternalDup(fd);
                }
                catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException)
                {
                    s_useFallbackLibc = true;
                }
            }
#endif
            return LibcDup(fd);
        }

        public static int Close(int fd)
        {
#if UNITY_OPENHARMONY && !UNITY_EDITOR
            if (!s_useFallbackLibc)
            {
                try
                {
                    return InternalClose(fd);
                }
                catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException)
                {
                    s_useFallbackLibc = true;
                }
            }
#endif
            return LibcClose(fd);
        }

        public static bool TryGetRegularFileInfo(int fd, out long length, out ulong dev, out ulong ino)
        {
            dev = 0;
            ino = 0;
#if UNITY_OPENHARMONY && !UNITY_EDITOR
            if (!s_useFallbackLibc)
            {
                try
                {
                    length = InternalGetRegularFileInfo(fd, out dev, out ino);
                    return length >= 0;
                }
                catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException)
                {
                    s_useFallbackLibc = true;
                }
            }
#endif
            return TryProbeSeekableLength(fd, out length);
        }

        public static string ReadLink(string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;

            byte[] buffer = new byte[1024];
#if UNITY_OPENHARMONY && !UNITY_EDITOR
            if (!s_useFallbackLibc)
            {
                try
                {
                    int len = InternalReadLink(path, buffer, buffer.Length);
                    if (len <= 0)
                        return null;
                    return Encoding.UTF8.GetString(buffer, 0, len);
                }
                catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException)
                {
                    s_useFallbackLibc = true;
                }
            }
#endif
            int utf8Count = Encoding.UTF8.GetByteCount(path);
            byte[] pathBytes = new byte[utf8Count + 1];
            Encoding.UTF8.GetBytes(path, 0, path.Length, pathBytes, 0);
            long readLen = LibcReadLink(pathBytes, buffer, (UIntPtr)(buffer.Length - 1)).ToInt64();
            if (readLen <= 0 || readLen >= buffer.Length)
                return null;

            return Encoding.UTF8.GetString(buffer, 0, (int)readLen);
        }

        /// <summary>
        /// Determines exact file length using stateless 1-byte pread probes without mutating kernel f_pos.
        /// Non-seekable descriptors (pipes, sockets, eventfds) immediately return -1 (ESPIPE).
        /// </summary>
        public static bool TryProbeSeekableLength(int fd, out long length)
        {
            length = -1;
            if (fd < 0)
                return false;

            byte[] probe = new byte[1];
            long first = Pread(fd, probe, 0, 1, 0);
            if (first < 0)
                return false;
            if (first == 0)
            {
                length = 0;
                return true;
            }

            long lo = 1;
            long hi = 65536;
            const long maxSearch = 1L << 40; // 1 TB ceiling

            while (hi < maxSearch)
            {
                long r = Pread(fd, probe, 0, 1, hi);
                if (r < 0)
                    return false;
                if (r == 0)
                    break;
                lo = hi + 1;
                hi <<= 1;
            }

            while (lo < hi)
            {
                long mid = lo + ((hi - lo) >> 1);
                long r = Pread(fd, probe, 0, 1, mid);
                if (r < 0)
                    return false;
                if (r > 0)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            length = lo;
            return true;
        }
    }

    internal sealed class PosixPreadStream : Stream
    {
        private int m_fd;
        private readonly long m_length;
        private readonly bool m_ownsFd;
        private long m_position;
        private bool m_disposed;

        public PosixPreadStream(int fd, long length, bool ownsFd = false)
        {
            if (fd < 0)
                throw new ArgumentOutOfRangeException(nameof(fd));
            if (length < 0)
                throw new ArgumentOutOfRangeException(nameof(length));

            m_fd = fd;
            m_length = length;
            m_ownsFd = ownsFd;
            m_position = 0;
        }

        public override bool CanRead => !m_disposed;
        public override bool CanSeek => !m_disposed;
        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                ThrowIfDisposed();
                return m_length;
            }
        }

        public override long Position
        {
            get
            {
                ThrowIfDisposed();
                return m_position;
            }
            set
            {
                ThrowIfDisposed();
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value));
                m_position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ThrowIfDisposed();
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            if (offset < 0)
                throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (buffer.Length - offset < count)
                throw new ArgumentException("Invalid offset and length.");

            if (count == 0 || m_position >= m_length)
                return 0;

            long remaining = m_length - m_position;
            if (count > remaining)
                count = (int)remaining;

            long bytesRead = PosixFileInterop.Pread(m_fd, buffer, offset, count, m_position);
            if (bytesRead < 0)
                throw new IOException("POSIX pread failed on archive file descriptor.");

            m_position += bytesRead;
            return (int)bytesRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long target;
            switch (origin)
            {
                case SeekOrigin.Begin:
                    target = offset;
                    break;
                case SeekOrigin.Current:
                    target = m_position + offset;
                    break;
                case SeekOrigin.End:
                    target = m_length + offset;
                    break;
                default:
                    throw new ArgumentException("Invalid SeekOrigin", nameof(origin));
            }

            if (target < 0)
                throw new IOException("An attempt was made to move the position before the beginning of the stream.");

            m_position = target;
            return m_position;
        }

        public override void Flush()
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (!m_disposed)
            {
                if (m_ownsFd && m_fd >= 0)
                {
                    PosixFileInterop.Close(m_fd);
                }
                m_fd = -1;
                m_disposed = true;
            }
            base.Dispose(disposing);
        }

        private void ThrowIfDisposed()
        {
            if (m_disposed)
                throw new ObjectDisposedException(nameof(PosixPreadStream));
        }
    }
}
#endif
