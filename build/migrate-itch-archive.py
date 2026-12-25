#!/usr/bin/env python3
"""Move registered Retromind itch.io packages out of the old Games directory."""

import argparse
import base64
import contextlib
import ctypes
from datetime import datetime
import fcntl
import hashlib
import json
import os
import re
import stat
import sys
import unicodedata
import uuid

MARKER = ".retromind-itch-archive-volume.json"
MANIFEST = ".retromind-itch-archive.json"
ARCHIVE_LOCK = ".retromind-itch-archive.lock"
APP_LOCK = ".retromind.instance.lock"
RECEIPT = "receipt.json"
LIMIT = 64 * 1024 * 1024
JOURNAL_LIMIT = 1024 * 1024 * 1024
PLATFORM = {"linux": "Linux", "windows": "Windows", "html": "HTML5"}
SUFFIXES = {1: (".zip",), 2: (".tar.gz", ".tgz"), 3: (".tar.bz2", ".tbz2"),
            4: (".tar.xz", ".txz"), 5: (".tar",), 6: (".7z",), 7: (".rar",)}
DIR = os.O_DIRECTORY | os.O_NOFOLLOW
LIBC = ctypes.CDLL(None, use_errno=True)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def encode(data):
    return base64.b64encode(data).decode("ascii")


def decode(data):
    return base64.b64decode(data, validate=True)


def json_bytes(data):
    return json.dumps(data, ensure_ascii=True, separators=(",", ":"), sort_keys=True).encode()


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"Duplicate JSON property: {key}")
        result[key] = value
    return result


def parse(data):
    return json.loads(data, object_pairs_hook=unique_object)


def valid_guid(value):
    return isinstance(value, str) and bool(re.fullmatch(r"[a-fA-F0-9-]{32,36}", value)) and uuid.UUID(value).int != 0


def safe_parts(path):
    require(isinstance(path, str) and 0 < len(path) <= 4096 and path == path.strip()
            and "\\" not in path and "://" not in path, f"Invalid relative path: {path!r}")
    parts = path.split("/")
    require(all(part not in ("", ".", "..") and not part.casefold().startswith((".retromind-", ".pending-"))
                and len(os.fsencode(part)) <= 255 and not any(unicodedata.category(char) == "Cc" for char in part)
                for part in parts), f"Invalid archive path: {path!r}")
    return parts


def sanitized(value, fallback, limit=180):
    value = "".join("_" if char in '/\\:<>"|?*' or unicodedata.category(char) == "Cc" else char for char in value)
    if limit == 0:
        value = value.encode("utf-16-le")[:120].decode("utf-16-le", errors="replace")
    value = value.strip(" .")
    if limit:
        value = value.encode()[:limit].decode(errors="ignore").rstrip(" .")
    return value if value and not value.startswith(".") else f"game-{fallback}"


def mount(fd):
    with open(f"/proc/self/fdinfo/{fd}", encoding="ascii") as info:
        return int(next(line.split()[1] for line in info if line.startswith("mnt_id:")))


def identity(fd):
    entry = os.fstat(fd)
    return {"MountId": mount(fd), "Inode": entry.st_ino, "DeviceMajor": os.major(entry.st_dev),
            "DeviceMinor": os.minor(entry.st_dev), "FileType": stat.S_IFMT(entry.st_mode)}


def position(fd):
    buffer = (ctypes.c_long * 32)()
    require(ctypes.sizeof(ctypes.c_long) == 8 and LIBC.fstatfs(fd, ctypes.byref(buffer)) == 0,
            "The filesystem identifier cannot be read on this Linux architecture")
    entry = identity(fd)
    if buffer[0] == 0xEF53 and buffer[7]:
        return f"E{buffer[7] & ((1 << 64) - 1):016X}:{entry['Inode']:016X}"
    return f"D{entry['DeviceMajor']:08X}{entry['DeviceMinor']:08X}:{entry['Inode']:016X}"


def same_entry(recorded, current):
    return isinstance(recorded, dict) and all(recorded.get(key) == value
                                             for key, value in current.items() if key != "MountId")


def exists(parent, name):
    try:
        os.stat(name, dir_fd=parent, follow_symlinks=False)
        return True
    except FileNotFoundError:
        return False


def exact_case(parent, name):
    # Refuse ambiguous spellings on both case-sensitive and case-insensitive media.
    matches = [candidate for candidate in os.listdir(parent) if candidate.casefold() == name.casefold()]
    require(matches in ([], [name]), f"Ambiguous capitalization: {name} ({', '.join(matches)})")
    return bool(matches)


@contextlib.contextmanager
def directory(root, parts, create=False, same_mount=True):
    with contextlib.ExitStack() as stack:
        current = root
        boundary = mount(root) if same_mount else None
        for part in parts:
            if create and not exact_case(current, part):
                os.mkdir(part, dir_fd=current)
                os.fsync(current)
            child = os.open(part, DIR, dir_fd=current)
            stack.callback(os.close, child)
            require(boundary is None or mount(child) == boundary, f"Mount boundary at {'/'.join(parts)}")
            require(exact_case(current, part), f"Directory changed: {'/'.join(parts)}")
            current = child
        yield current


@contextlib.contextmanager
def absolute_directory(path):
    require(os.path.isabs(path) and os.path.normpath(path) == path, f"Use a normalized absolute directory: {path}")
    with contextlib.ExitStack() as stack:
        top = os.open("/", DIR)
        stack.callback(os.close, top)
        with directory(top, path.strip("/").split("/") if path != "/" else [], same_mount=False) as fd:
            yield fd


def file_stamp(fd):
    entry = os.fstat(fd)
    change_seconds, change_nanos = divmod(entry.st_ctime_ns, 10**9)
    write_seconds, write_nanos = divmod(entry.st_mtime_ns, 10**9)
    return {"Identity": identity(fd), "Size": entry.st_size, "ChangeSeconds": change_seconds,
            "ChangeNanoseconds": change_nanos, "WriteSeconds": write_seconds,
            "WriteNanoseconds": write_nanos, "Mode": stat.S_IMODE(entry.st_mode)}


@contextlib.contextmanager
def regular(parent, name):
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=parent)
    with os.fdopen(fd, "rb") as stream:
        file = os.fstat(fd)
        require(stat.S_ISREG(file.st_mode) and file.st_nlink == 1 and mount(fd) == mount(parent),
                f"{name}: expected a regular file with one link on the same filesystem")
        yield stream
        seen = os.stat(name, dir_fd=parent, follow_symlinks=False)
        require((file.st_dev, file.st_ino, file.st_ctime_ns) == (seen.st_dev, seen.st_ino, seen.st_ctime_ns),
                f"File changed while reading: {name}")


def read(parent, name, maximum=LIMIT):
    with regular(parent, name) as stream:
        data = stream.read(maximum + 1)
        require(len(data) <= maximum, f"File exceeds its size limit: {name}")
        return data


@contextlib.contextmanager
def lock(parent, name):
    with regular(parent, name) as stream:
        try:
            fcntl.flock(stream, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise ValueError(f"{name} is locked. Close Retromind and retry.") from error
        yield


def verify_binding(binding, stamp, parent, path):
    if binding is None:
        return
    recorded = binding["Stamp"]
    require(same_entry(binding["Parent"], identity(parent)) and same_entry(recorded["Identity"], stamp["Identity"])
            and all(recorded.get(key) == stamp[key] for key in ("Size", "ChangeSeconds", "ChangeNanoseconds",
                                                               "WriteSeconds", "WriteNanoseconds"))
            and recorded.get("Mode", 0) in (0, stamp["Mode"]), f"File binding changed: {path}")


def verify_payload(parent, name, receipt):
    with regular(parent, name) as stream:
        stamp = file_stamp(stream.fileno())
        require(stamp["Size"] == receipt["Length"] > 0, f"Unexpected size: {receipt['PackagePath']}")
        checksum = hashlib.sha256()
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            checksum.update(chunk)
        require(checksum.hexdigest() == receipt["Sha256"].lower(), f"SHA-256 differs: {receipt['PackagePath']}")
        return stamp


def optional_positive(value):
    return value is None or type(value) is int and value > 0


def label(value, allow_path_characters=False):
    return value is None or isinstance(value, str) and 0 < len(value) <= 200 and value.strip() == value and (
        allow_path_characters or not any(char in value for char in ("/", "\\", "?"))) and not any(
        unicodedata.category(char) == "Cc" for char in value)


def receipt_path(receipt):
    parts = safe_parts(receipt["PackagePath"])
    platform = PLATFORM[receipt["Platform"]]
    game, upload, build = (receipt.get(field) for field in ("GameId", "UploadId", "BuildId"))
    origin = receipt["Origin"]
    evidence = receipt["Evidence"]
    offer = evidence["Offer"]
    validator = evidence.get("Validator")
    require(valid_guid(receipt["Generation"]) and receipt["Title"] is not None and label(receipt["Title"])
            and type(receipt["Length"]) is int and re.fullmatch(r"[a-fA-F0-9]{64}", receipt["Sha256"])
            and datetime.fromisoformat(receipt["ArchivedAt"]).year > 1
            and all(type(receipt.get(flag, False)) is bool for flag in ("ReadablePath", "InPlace"))
            and origin in (0, 1, 2, 3) and all(optional_positive(value) for value in (game, upload, build))
            and (upload is None or game is not None) and (build is None or upload is not None)
            and (origin == 3 or game is not None and upload is not None and receipt.get("Product") is None)
            and (origin != 1 or build is not None) and (origin not in (0, 2) or build is None)
            and (origin == 3 or receipt.get("ManualVersion") is None and receipt.get("ProviderTitle") is None)
            and label(receipt.get("ManualVersion"), allow_path_characters=True) and label(receipt.get("ProviderTitle"))
            and all(label(offer.get(field)) for field in ("Filename", "DisplayName", "Channel", "Version", "DeveloperVersion"))
            and all(optional_positive(offer.get(field)) for field in ("CatalogLength", "BuildNumber", "ParentBuildId"))
            and (validator is None or origin != 3 and validator["Length"] == receipt["Length"] and
                 all(re.fullmatch(r"[a-fA-F0-9]{64}", validator[field]) for field in ("Validator", "Resource"))),
            f"Invalid package receipt: {receipt['PackagePath']}")
    suffixes = SUFFIXES[receipt["Format"]]
    require(parts[-1].lower().endswith(suffixes), f"Unrecognized package extension: {receipt['PackagePath']}")
    if receipt.get("InPlace"):
        require(not receipt.get("ReadablePath") and receipt["Origin"] == 3, f"Invalid in-place receipt: {receipt['PackagePath']}")
        return "in-place", parts
    if receipt.get("ReadablePath"):
        require(parts[-1] != RECEIPT and all(sanitized(part, "Package", 240) == part for part in parts),
                f"Invalid managed path: {receipt['PackagePath']}")
        if len(parts) == 4 and parts[1] == platform:
            return "new", parts
        if len(parts) == 5 and parts[0] == "Games" and parts[2] == platform:
            return "readable", parts
    product = receipt.get("Product") or str(receipt["GameId"])
    if not receipt.get("ReadablePath") and parts == ["Games", sanitized(receipt["Title"], product, 0) + "-" + product,
                                                     uuid.UUID(receipt["Generation"]).hex, "package" + suffixes[0]]:
        return "guid", parts
    raise ValueError(f"Unrecognized managed path: {receipt['PackagePath']}")


def overlaps(first, second):
    return first == second or first.startswith(second.rstrip("/") + "/") or second.startswith(first.rstrip("/") + "/")


def open_jobs(archive, data, settings, state, old_paths, archive_id):
    if not exists(state, "downloads.json"):
        return
    queue = parse(read(state, "downloads.json", 2 * 1024 * 1024))
    if isinstance(queue, list):
        queue = {"Jobs": queue}
    require(isinstance(queue.get("Jobs"), list), "Download queue has no valid job list")
    for section in ("Jobs", "PendingArchiveJobs", "PendingItchCleanup"):
        jobs = queue.get(section) or []
        require(isinstance(jobs, list), f"Invalid download queue section: {section}")
        for job in jobs:
            if job["Store"] != 2:
                continue
            require(isinstance(job["State"], int) and 0 <= job["State"] <= 11, f"Unrecognized itch.io job state: {job['Id']}")
            itch = job["Itch"]
            require(isinstance(itch, dict), f"Unknown itch.io job format: {job['Id']}")
            if section == "Jobs" and job["State"] in (8, 10) and not job.get("PendingInstallation") and not job.get("ItchCommitStarted"):
                continue
            targets = [(itch.get(key) or {}).get("Target") for key in ("Archive", "ArchivedSource")]
            for target in filter(None, targets):
                stored = os.path.normpath(os.path.join(data, target["Path"]))
                require(target["Id"] != archive_id and target["Inode"] != settings["ItchArchiveInode"]
                        and stored != archive, f"Open itch.io archive job: {job['Id']}")
            local = itch.get("LocalSource")
            if local:
                path = os.path.normpath(os.path.join(data, local["Path"]))
                require(not any(overlaps(path, os.path.join(archive, old)) for old in old_paths),
                        f"Open job uses a moving local source: {job['Id']}")


def topology(root, parent):
    with contextlib.ExitStack() as stack:
        current = root
        for part in parent:
            if not exact_case(current, part):
                return False
            current = stack.enter_context(directory(current, [part]))
        return True


def plan(root, archive_id, manifest_data):
    manifest = parse(manifest_data)
    require(manifest["Version"] in (1, 2, 4, 5, 6) and manifest["Archive"] == archive_id
            and isinstance(manifest["Packages"], list) and len(manifest["Packages"]) <= 16384, "Unsupported or unrelated manifest")
    require(not manifest.get("Removal") and not manifest.get("Cleanup"), "Resolve pending archive removal or cleanup first")
    paths, packages, product_folders, folder_owners = set(), {}, {}, {}
    kinds = set()
    for receipt in manifest["Packages"]:
        kind, parts = receipt_path(receipt)
        generation = receipt["Generation"]
        require(generation not in packages and receipt["PackagePath"].casefold() not in paths, "Duplicate generation or path")
        packages[generation] = (kind, parts, receipt)
        paths.add(receipt["PackagePath"].casefold())
        if kind == "in-place":
            continue
        kinds.add("new" if kind == "new" else "old")
        product = receipt.get("Product") or str(receipt["GameId"])
        require(re.fullmatch(r"[1-9][0-9]*|[0-9a-f]{32}", product) and product != "0" * 32, f"Invalid product: {product}")
        if kind in ("readable", "new"):
            name = parts[0 if kind == "new" else 1]
            require(folder_owners.setdefault(name.casefold(), product) == product
                    and product_folders.setdefault(product, name) == name, "Inconsistent game folder ownership")
    require(kinds != {"new", "old"}, "The manifest mixes old and new managed package layouts")
    bindings = manifest.get("FileBindings") or {}
    for field in ("FileBindings", "Associations", "VersionOverrides", "Observations"):
        entries = manifest.get(field) or {}
        require(isinstance(entries, dict) and set(entries).issubset(packages), f"Unknown generation in {field}")
    old = set()
    moves = []
    new_packages = []
    totals = []
    allocated = {name.casefold() for name in os.listdir(root)}
    destination_folders = set()
    protected = set()
    cleanup_dirs = {}
    ordered = sorted(packages.values(), key=lambda record: (record[0] != "readable", record[2]["PackagePath"]))
    for kind, parts, receipt in ordered:
        source = receipt["PackagePath"]
        with directory(root, parts[:-1]) as parent:
            stamp = verify_payload(parent, parts[-1], receipt)
            verify_binding(bindings.get(receipt["Generation"]), stamp, parent, source)
            totals.append({"generation": receipt["Generation"], "path": source, "bytes": receipt["Length"], "sha256": receipt["Sha256"]})
            old_receipt = None
            if kind != "in-place":
                old_receipt = read(parent, RECEIPT, 1024 * 1024)
                require(parse(old_receipt) == receipt, f"Receipt disagrees with the manifest: {source}")
            if kind in ("in-place", "new"):
                new_packages.append(receipt)
                continue
            require(set(os.listdir(parent)) == {parts[-1], RECEIPT}, f"Foreign or missing file in generation: {source}")
            old.add("/".join(parts[:-1]).casefold())
            for count in range(1, len(parts) - 1):
                path = "/".join(parts[:count])
                if path not in cleanup_dirs:
                    with directory(root, parts[:count]) as ancestor:
                        cleanup_dirs[path] = identity(ancestor)
            product = receipt.get("Product") or str(receipt["GameId"])
            if product not in product_folders:
                for number in range(1, 10001):
                    name = sanitized(receipt["Title"], "Game")
                    candidate = name if number == 1 else f"{name} ({number})"
                    if candidate.casefold() not in allocated and candidate.casefold() not in folder_owners:
                        product_folders[product] = candidate
                        folder_owners[candidate.casefold()] = product
                        break
                require(product in product_folders, f"No unambiguous directory for {source}")
            name = product_folders[product]
            # An old title may itself be Games. The old scaffold must not become
            # that title's new directory while it still contains old generations.
            if name == "Games":
                new_name = "Games (2)"
                require(new_name.casefold() not in folder_owners, f"Target game folder is occupied: {new_name}")
                product_folders[product] = name = new_name
                folder_owners[new_name.casefold()] = product
            if name.casefold() not in destination_folders:
                require(not any(word.casefold() == name.casefold() for word in os.listdir(root)), f"Target game folder is occupied: {name}")
                destination_folders.add(name.casefold())
            if kind == "readable":
                target_parts = [name, *parts[2:]]
            else:
                offer = receipt["Evidence"]["Offer"]
                version = receipt.get("ManualVersion") or offer.get("Version") or (
                    "Build " + str(receipt["BuildId"]) if receipt.get("BuildId") is not None else "Package")
                target_parts = [name, PLATFORM[receipt["Platform"]], sanitized(version, "Package"), parts[-1]]
            target = "/".join(target_parts)
            receipt_path(dict(receipt, ReadablePath=True, PackagePath=target))
            target_parent = "/".join(target_parts[:-1]).casefold()
            require(target_parent not in protected, f"Target version collides: {target}; resolve the conflict first")
            protected.add(target_parent)
            updated = dict(receipt, ReadablePath=True, PackagePath=target)
            new_packages.append(updated)
            moves.append({"old": source, "new": target, "oldReceipt": encode(old_receipt),
                          "newReceipt": encode(json_bytes(updated)), "parent": identity(parent),
                          "stamp": stamp, "generation": receipt["Generation"], "bytes": receipt["Length"],
                          "sha256": receipt["Sha256"]})
    for kind, parts, receipt in ordered:
        if kind == "in-place":
            require(not any(overlaps(receipt["PackagePath"].casefold(), parent) for parent in old | protected),
                    f"In-place package overlaps a managed generation: {receipt['PackagePath']}")
    index = {receipt["Generation"]: receipt for receipt in new_packages}
    new_manifest = dict(manifest, Version=6, Packages=[index[entry["Generation"]] for entry in manifest["Packages"]])
    for move in moves:
        if move["generation"] not in bindings:
            if new_manifest.get("FileBindings") is None:
                new_manifest["FileBindings"] = {}
            new_manifest["FileBindings"][move["generation"]] = {"Stamp": move["stamp"], "Parent": move["parent"]}
    return moves, totals, json_bytes(new_manifest) if moves else manifest_data, cleanup_dirs


def rename(source, old, target, new, flags=1):
    if LIBC.renameat2(source, os.fsencode(old), target, os.fsencode(new), flags) != 0:
        error = ctypes.get_errno()
        raise OSError(error, os.strerror(error), new)


def atomic_write(parent, name, data, temporary, previous=None):
    if not exists(parent, temporary):
        fd = os.open(".", os.O_TMPFILE | os.O_WRONLY, 0o600, dir_fd=parent)
        with os.fdopen(fd, "wb") as stream:
            if previous is not None:
                mode = os.stat(name, dir_fd=parent, follow_symlinks=False).st_mode
                os.fchmod(fd, stat.S_IMODE(mode))
            stream.write(data)
            stream.flush()
            os.fsync(fd)
            link = f"/proc/self/fd/{fd}".encode()
            if LIBC.linkat(-100, link, parent, os.fsencode(temporary), 0x400) != 0:  # AT_SYMLINK_FOLLOW
                error = ctypes.get_errno()
                raise OSError(error, os.strerror(error), temporary)
        os.fsync(parent)
    require(read(parent, temporary, JOURNAL_LIMIT) == data, f"Unexpected temporary file: {temporary}")
    if previous is None:
        rename(parent, temporary, parent, name)
    else:
        require(read(parent, name) == previous, f"Metadata changed: {name}")
        rename(parent, temporary, parent, name, flags=2)  # RENAME_EXCHANGE
        if read(parent, temporary) != previous:
            require(read(parent, name) == data, f"Concurrent writer changed both copies of {name}")
            rename(parent, temporary, parent, name, flags=2)
            os.fsync(parent)
            raise ValueError(f"Concurrent writer changed {name}")
        os.unlink(temporary, dir_fd=parent)
    os.fsync(parent)


def inspect_move(root, move, temporary):
    names = [(key, safe_parts(move[key])) for key in ("old", "new")]
    locations = [(key, parts) for key, parts in names if topology(root, parts[:-1])]
    require(len(locations) == 1, f"Generation missing or present at both paths: {move['old']} → {move['new']}")
    key, parts = locations[0]
    with directory(root, parts[:-1]) as parent:
        require(same_entry(move["parent"], identity(parent)), f"Generation directory was replaced: {move[key]}")
        require(set(os.listdir(parent)) in ({parts[-1], RECEIPT}, {parts[-1], RECEIPT, temporary}),
                f"Foreign file in generation: {move[key]}")
        receipt = read(parent, RECEIPT, 1024 * 1024)
        allowed = [decode(move["oldReceipt"]), decode(move["newReceipt"])]
        require(receipt in allowed, f"Receipt changed: {move[key]}")
        if exists(parent, temporary):
            require(read(parent, temporary, 1024 * 1024) in allowed, f"Unknown staged receipt: {move[key]}")
        stamp = verify_payload(parent, parts[-1], parse(receipt))
        verify_binding({"Stamp": move["stamp"], "Parent": move["parent"]}, stamp, parent, move[key])
    return key, receipt


def verify_unchanged_packages(root, journal):
    moving = {move["generation"] for move in journal["moves"]}
    manifest = parse(decode(journal["oldManifest"]))
    for receipt in manifest["Packages"]:
        if receipt["Generation"] not in moving:
            parts = safe_parts(receipt["PackagePath"])
            with directory(root, parts[:-1]) as parent:
                stamp = verify_payload(parent, parts[-1], receipt)
                verify_binding((manifest.get("FileBindings") or {}).get(receipt["Generation"]), stamp, parent, receipt["PackagePath"])


def verify_root(root, path):
    with absolute_directory(path) as current:
        require(identity(current) == identity(root), f"Archive mount or directory changed: {path}")


def remove_empty(root, parts, recorded):
    if not topology(root, parts):
        return
    with directory(root, parts[:-1]) as parent, directory(parent, parts[-1:]) as child:
        if same_entry(recorded, identity(child)) and not os.listdir(child):
            os.rmdir(parts[-1], dir_fd=parent)
            os.fsync(parent)


def transact(root, journal, rollback=False, verify=False):
    verify_root(root, journal["archive"])
    desired = "old" if rollback else "new"
    temporary = ".retromind-migration-" + journal["plan"][:24]
    old = decode(journal["oldManifest"])
    new = decode(journal["newManifest"])
    manifest = read(root, MANIFEST)
    require(manifest in (old, new), "The manifest changed after preparing the rollback journal")
    if exists(root, temporary):
        require(read(root, temporary) in (old, new), "A foreign staged manifest exists")
    verify_unchanged_packages(root, journal)
    states = [inspect_move(root, move, temporary) for move in journal["moves"]]
    if verify:
        label = "old" if manifest == old else "new"
        require(all(key == label and receipt == decode(move[label + "Receipt"])
                    for move, (key, receipt) in zip(journal["moves"], states)), "Interrupted migration; apply or roll back first")
        return label
    for move, (place, actual) in zip(journal["moves"], states):
        verify_root(root, journal["archive"])
        source = safe_parts(move[place])
        target = safe_parts(move[desired])
        if place != desired:
            with directory(root, source[:-2]) as source_parent, directory(root, target[:-2], create=True) as target_parent:
                require(not exact_case(target_parent, target[-2]), f"Target appeared: {move[desired]}")
                rename(source_parent, source[-2], target_parent, target[-2])
                os.fsync(source_parent)
                os.fsync(target_parent)
        with directory(root, target[:-1]) as parent:
            require(same_entry(move["parent"], identity(parent)), f"Generation changed: {move[desired]}")
            after = decode(move[desired + "Receipt"])
            if exists(parent, temporary) and read(parent, temporary) != after:
                os.unlink(temporary, dir_fd=parent)
            if actual != after:
                atomic_write(parent, RECEIPT, after, temporary, actual)
            elif exists(parent, temporary):
                os.unlink(temporary, dir_fd=parent)
                os.fsync(parent)
    final = old if rollback else new
    verify_root(root, journal["archive"])
    if exists(root, temporary) and read(root, temporary) != final:
        os.unlink(temporary, dir_fd=root)
    if manifest != final:
        atomic_write(root, MANIFEST, final, temporary, manifest)
    elif exists(root, temporary):
        os.unlink(temporary, dir_fd=root)
        os.fsync(root)
    require(transact(root, journal, verify=True) == desired, "Final verification failed")
    if not rollback:
        cleanup_dirs = journal["cleanupDirs"]
        for path in sorted(cleanup_dirs, key=lambda path: (-path.count("/"), path)):
            remove_empty(root, safe_parts(path), cleanup_dirs[path])
    return desired


def show(journal, state):
    for package in journal["totals"]:
        print(f"{package['generation']}  {package['bytes']} B  SHA-256 {package['sha256']}  {package['path']}")
    for move in journal["moves"]:
        print(f"{move['old']} → {move['new']} (Manifest, receipt.json, Dateibindung)")
    print(f"{len(journal['totals'])} Pakete, {sum(item['bytes'] for item in journal['totals'])} B, "
          f"{len(journal['moves'])} Pfadänderungen, Stand: {state}")
    print(f"Plan: {journal['plan']}")


def main(args):
    with contextlib.ExitStack() as stack:
        root = stack.enter_context(absolute_directory(args.archive_root))
        data = stack.enter_context(absolute_directory(args.data_root))
        stack.enter_context(lock(data, APP_LOCK))
        settings = parse(read(data, "app_settings.json", 32 * 1024 * 1024))["Downloads"]
        configured = (os.path.join(settings["GameArchiveRoot"], "itch.io") if settings.get("GameArchiveRoot")
                      else settings["ItchArchiveDirectory"])
        require(os.path.normpath(os.path.join(args.data_root, configured)) == args.archive_root and
                settings["ItchArchiveInode"] == identity(root)["Inode"] and settings["ItchArchiveFileSystem"] == position(root),
                "Profile does not identify this archive directory and filesystem")
        require(not overlaps(args.archive_root, os.path.join(args.data_root, "State")), "Archive overlaps profile state")
        stack.enter_context(lock(root, ARCHIVE_LOCK))
        stack.enter_context(lock(root, MARKER))
        marker_data = read(root, MARKER, 4096)
        marker = parse(marker_data)
        archive_id = marker["Id"]
        require(marker["Version"] == 1 and valid_guid(archive_id) and settings["ItchArchiveIdentity"] == archive_id,
                "Archive ID does not match the profile")
        require(not any(name.startswith((".pending-", ".retromind-removal", ".retromind-local-transfer",
                                         ".retromind-reservation-")) for name in os.listdir(root)),
                "Resolve pending publication, removal or transfer first")
        state = stack.enter_context(directory(data, ["State"]))
        if exists(state, "downloads.json.lock"):
            stack.enter_context(lock(state, "downloads.json.lock"))
        journal_name = "itch-archive-migration-" + uuid.UUID(archive_id).hex + ".json"
        staged_journal = journal_name + ".pending"
        archive_identity = identity(root)
        existing = journal_name if exists(state, journal_name) else staged_journal if exists(state, staged_journal) else None
        if existing:
            journal_data = read(state, existing, JOURNAL_LIMIT)
            journal = parse(journal_data)
            fingerprint = journal.pop("plan")
            require(digest(json_bytes(journal)) == fingerprint, "The rollback journal is damaged")
            journal["plan"] = fingerprint
            require(journal["archive"] == args.archive_root and journal["data"] == args.data_root
                    and same_entry(journal["root"], archive_identity) and journal["marker"] == digest(marker_data),
                    "The rollback journal belongs to a different archive or profile")
        else:
            require(not args.rollback, "No rollback journal for this archive")
            manifest = read(root, MANIFEST)
            moves, totals, new, cleanup_dirs = plan(root, archive_id, manifest)
            journal = {"archive": args.archive_root, "data": args.data_root, "root": archive_identity, "marker": digest(marker_data),
                       "oldManifest": encode(manifest), "newManifest": encode(new), "totals": totals, "moves": moves,
                       "cleanupDirs": cleanup_dirs}
            journal["plan"] = digest(json_bytes(journal))
        old_paths = ["/".join(safe_parts(move[key])[:-1]) for move in journal["moves"] for key in ("old", "new")]
        open_jobs(args.archive_root, args.data_root, settings, state, old_paths, archive_id)
        if args.apply:
            require(args.expect_plan == journal["plan"], "Preview again and pass its Plan value with --expect-plan")
            if journal["moves"]:
                verify_root(root, args.archive_root)
                if not existing:
                    atomic_write(state, journal_name, json_bytes(journal), staged_journal)
                    require(parse(read(state, journal_name, JOURNAL_LIMIT)) == journal, "Cannot verify the persistent rollback journal")
                elif existing == staged_journal:
                    rename(state, staged_journal, state, journal_name)
                    os.fsync(state)
                result = transact(root, journal)
            else:
                result = "unverändert"
        elif args.rollback:
            require(args.expect_plan == journal["plan"], "Pass the rollback journal's Plan value with --expect-plan")
            result = transact(root, journal, rollback=True)
        elif existing:
            try:
                result = transact(root, journal, verify=True)
            except ValueError:
                if args.verify:
                    raise
                result = "nicht vollständig geprüft"
        else:
            result = "Vorschau" if journal["moves"] else "unverändert"
            require(not args.verify or not journal["moves"], "The archive still uses the previous layout")
        show(journal, result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive-root", required=True, help="Absolute path of the itch.io archive")
    parser.add_argument("--data-root", required=True, help="Absolute path of the matching Retromind profile")
    operation = parser.add_mutually_exclusive_group()
    operation.add_argument("--apply", action="store_true")
    operation.add_argument("--rollback", action="store_true")
    operation.add_argument("--verify", action="store_true")
    parser.add_argument("--expect-plan", help="Plan hash from the preview or persistent rollback journal")
    try:
        main(parser.parse_args())
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        print(f"Stopp: {error}", file=sys.stderr)
        sys.exit(1)
