#define _POSIX_C_SOURCE 200809L
#include <archive.h>
#include <archive_entry.h>
#include <fcntl.h>
#include <locale.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <unistd.h>

static int copy_data(struct archive *reader, int64_t size)
{
    char buffer[128 * 1024];
    la_ssize_t count;
    while ((count = archive_read_data(reader, buffer, sizeof(buffer))) > 0) {
        if (size >= 0) {
            if (count > size)
                return 0;
            size -= count;
        }
        if (fwrite(buffer, 1, (size_t)count, stdout) != (size_t)count)
            return 0;
    }
    return count == 0 && size <= 0;
}

static void write_le(unsigned char *out, uint64_t value, int bytes)
{
    for (int i = 0; i < bytes; i++) {
        out[i] = (unsigned char)value;
        value >>= 8;
    }
}

// Only emit pathname, type, permissions, size and verified payload. The caller owns all extraction paths.
static int emit_entries(struct archive *reader)
{
    struct archive_entry *entry;
    int result;
    while ((result = archive_read_next_header(reader, &entry)) == ARCHIVE_OK) {
        const char *path = archive_entry_pathname_utf8(entry);
        size_t length = path ? strlen(path) : 0;
        mode_t type = archive_entry_filetype(entry);
        int64_t size = archive_entry_size(entry);
        if (length == 0 || length > 8192 || (type != AE_IFREG && type != AE_IFDIR) ||
            !archive_entry_size_is_set(entry) || size < 0 || (type == AE_IFDIR && size != 0) ||
            archive_entry_symlink(entry) || archive_entry_hardlink(entry) ||
            archive_entry_is_encrypted(entry) || archive_entry_sparse_count(entry))
            return 0;

        unsigned char header[16];
        write_le(header, length, 4);
        write_le(header + 4, type | archive_entry_perm(entry), 4);
        write_le(header + 8, (uint64_t)size, 8);
        if (fwrite(header, 1, sizeof(header), stdout) != sizeof(header) ||
            fwrite(path, 1, length, stdout) != length || !copy_data(reader, size))
            return 0;
    }
    return result == ARCHIVE_EOF;
}

static int read_vint(const unsigned char *data, size_t limit, size_t *index, uint64_t *value)
{
    *value = 0;
    for (unsigned shift = 0; shift < 63 && *index < limit; shift += 7) {
        unsigned char byte = data[(*index)++];
        *value |= (uint64_t)(byte & 0x7f) << shift;
        if ((byte & 0x80) == 0)
            return 1;
    }
    return 0;
}

// Libarchive can report EOF for a RAR missing its last header. Require a single-volume
// archive and a complete end record. The decoder also checks the header CRC.
static int rar_end(int fd, off_t *expected_size)
{
    static const unsigned char magic[] = {'R', 'a', 'r', '!', 0x1a, 7};
    struct stat input;
    unsigned char start[32], end[8];
    if (fstat(fd, &input) != 0 || input.st_size < (off_t)sizeof(start) ||
        pread(fd, start, sizeof(start), 0) != (ssize_t)sizeof(start) || memcmp(start, magic, sizeof(magic)))
        return 0;

    *expected_size = input.st_size;
    if (start[6] == 0) {
        if (start[9] != 0x73 || (start[10] & 1) != 0 || pread(fd, end, 7, input.st_size - 7) != 7 ||
            end[2] != 0x7b || (end[3] & 1) != 0 || end[5] != 7 || end[6] != 0)
            return 0;
        return ARCHIVE_FORMAT_RAR;
    }

    // Complete RAR5 end records (including CRC) with zero end flags and optional skip flag.
    static const unsigned char end_block[] = {0x19, 0xb2, 0x3a, 0x35, 3, 5, 0, 0};
    static const unsigned char end_skip_block[] = {0x1d, 0x77, 0x56, 0x51, 3, 5, 4, 0};
    if (start[6] != 1 || start[7] != 0 || pread(fd, end, 8, input.st_size - 8) != 8 ||
        (memcmp(end, end_block, sizeof(end_block)) && memcmp(end, end_skip_block, sizeof(end_skip_block))))
        return 0;
    size_t index = 12;
    uint64_t size, type, flags, extra, archive_flags;
    if (!read_vint(start, 15, &index, &size) || size > (uint64_t)input.st_size - index || size < 3)
        return 0;
    size_t limit = size < sizeof(start) - index ? index + (size_t)size : sizeof(start);
    if (!read_vint(start, limit, &index, &type) || type != 1 ||
        !read_vint(start, limit, &index, &flags) || (flags & ~UINT64_C(5)) != 0 ||
        ((flags & 1) != 0 && !read_vint(start, limit, &index, &extra)) ||
        !read_vint(start, limit, &index, &archive_flags) || (archive_flags & 1) != 0)
        return 0;
    return ARCHIVE_FORMAT_RAR_V5;
}

int main(int argc, char **argv)
{
    // Bound codec dictionaries and metadata allocations independently of the managed extraction budget.
    const struct rlimit memory = {256 * 1024 * 1024, 256 * 1024 * 1024};
    if ((argc != 4 && argc != 5) || prctl(PR_SET_PDEATHSIG, SIGKILL) < 0 || getppid() != strtol(argv[1], NULL, 10) ||
        setrlimit(RLIMIT_AS, &memory) < 0 || !setlocale(LC_CTYPE, "C.UTF-8"))
        return EXIT_FAILURE;

    int fd = strcmp(argv[3], "-") == 0 ? STDIN_FILENO : open(argv[3], O_RDONLY | O_CLOEXEC);
    if (fd < 0)
        return EXIT_FAILURE;
    struct archive *reader = archive_read_new();
    if (!reader) {
        close(fd);
        return EXIT_FAILURE;
    }

    int raw = strcmp(argv[2], "bzip2") == 0 || strcmp(argv[2], "xz") == 0;
    int setup = ARCHIVE_FATAL;
    off_t rar_size = 0;
    int rar_format = 0;
    if (raw && archive_read_set_format(reader, ARCHIVE_FORMAT_RAW) == ARCHIVE_OK)
        setup = archive_read_append_filter(reader, strcmp(argv[2], "bzip2") == 0 ? ARCHIVE_FILTER_BZIP2 : ARCHIVE_FILTER_XZ);
    else if (strcmp(argv[2], "7z") == 0)
        setup = archive_read_support_format_7zip(reader);
    else if (argc == 5 && strcmp(argv[2], "rar") == 0) {
        rar_format = rar_end(fd, &rar_size);
        if (rar_format == ARCHIVE_FORMAT_RAR)
            setup = archive_read_support_format_rar(reader);
        else if (rar_format == ARCHIVE_FORMAT_RAR_V5)
            setup = archive_read_support_format_rar5(reader);
    }

    int ok = 0;
    if (setup == ARCHIVE_OK && archive_read_open_fd(reader, fd, 64 * 1024) == ARCHIVE_OK) {
        if (raw) {
            struct archive_entry *entry;
            if (archive_read_next_header(reader, &entry) == ARCHIVE_OK) {
                if (fd == STDIN_FILENO) {
                    unsigned char header[512];
                    ok = archive_read_data(reader, header, sizeof(header)) == (la_ssize_t)sizeof(header) &&
                         fwrite(header, 1, sizeof(header), stdout) == sizeof(header);
                } else {
                    struct stat input;
                    ok = fstat(fd, &input) == 0 && copy_data(reader, -1) &&
                         archive_read_next_header(reader, &entry) == ARCHIVE_EOF &&
                         archive_filter_bytes(reader, -1) == input.st_size;
                }
            }
        } else {
            ok = emit_entries(reader);
            if (rar_format != 0) {
                // Libarchive versions stop at different offsets inside the validated RAR5 end record.
                off_t consumed = archive_filter_bytes(reader, -1);
                off_t minimum = rar_format == ARCHIVE_FORMAT_RAR_V5 ? rar_size - 8 : rar_size;
                ok = ok && consumed >= minimum && consumed <= rar_size;
            }
        }
        if (archive_read_close(reader) != ARCHIVE_OK)
            ok = 0;
    }
    archive_read_free(reader);
    close(fd);
    if (!ok || fflush(stdout) != 0)
        return EXIT_FAILURE;
    if (rar_format != 0) {
        // Some libarchive builds accept RAR payloads with invalid checksums. Reuse the bundled
        // 7-Zip verifier only after the managed writer has bounded and validated the output.
        execl(argv[4], argv[4], "t", rar_format == ARCHIVE_FORMAT_RAR ? "-tRar" : "-tRar5",
              "-mmt=1", "-bd", "-bso0", "-bsp0", "-bse0", "-p-", "--", argv[3], (char *)NULL);
        return EXIT_FAILURE;
    }
    return EXIT_SUCCESS;
}
