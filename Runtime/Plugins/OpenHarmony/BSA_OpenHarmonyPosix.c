// Better Streaming Assets - OpenHarmony POSIX helper for IL2CPP
// Compiled only for OpenHarmony player builds (see BSA_OpenHarmonyPosix.c.meta).

#include <stdint.h>
#include <unistd.h>
#include <sys/types.h>
#include <sys/stat.h>

#ifdef __cplusplus
extern "C" {
#endif

int64_t BSA_PosixPread(int32_t fd, void* buf, int64_t count, int64_t offset)
{
    if (fd < 0 || buf == 0 || count < 0 || offset < 0)
        return -1;
    if (count == 0)
        return 0;
    return (int64_t)pread((int)fd, buf, (size_t)count, (off_t)offset);
}

int32_t BSA_PosixDup(int32_t fd)
{
    if (fd < 0)
        return -1;
    return (int32_t)dup((int)fd);
}

int32_t BSA_PosixClose(int32_t fd)
{
    if (fd < 0)
        return -1;
    return (int32_t)close((int)fd);
}

int64_t BSA_PosixGetRegularFileInfo(int32_t fd, uint64_t* outDev, uint64_t* outIno)
{
    struct stat st;
    if (fd < 0)
        return -1;
    if (fstat((int)fd, &st) != 0)
        return -1;
    if (!S_ISREG(st.st_mode))
        return -1;
    if (outDev != 0)
        *outDev = (uint64_t)st.st_dev;
    if (outIno != 0)
        *outIno = (uint64_t)st.st_ino;
    return (int64_t)st.st_size;
}

int32_t BSA_PosixReadLink(const char* path, char* buf, int32_t bufSize)
{
    if (path == 0 || buf == 0 || bufSize <= 1)
        return -1;
    ssize_t len = readlink(path, buf, (size_t)(bufSize - 1));
    if (len < 0)
        return -1;
    buf[len] = '\0';
    return (int32_t)len;
}

#ifdef __cplusplus
}
#endif
