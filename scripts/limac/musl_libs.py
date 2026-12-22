"""Lets Alpine (musl) load the llama.cpp libraries that come with LLamaSharp: python musl_libs.py FOLDER

They ask for each other as "libggml.so.0" and look in the vendor's build folder, but the files are called "libggml.so".
glibc finds them anyway, because they are already loaded under that name; musl does not. The names are corrected inside
the files, in place: "libggml.so.0" becomes "libggml.so", and the search folder becomes the library's own.
"""
import pathlib
import re
import struct
import sys

NEEDED, STRTAB, SONAME, RUNPATH = 1, 5, 14, 29


def fix(folder):
    """Corrects every llama.cpp library under folder and returns how many. Raises when one is not as expected."""
    files = [f for f in pathlib.Path(folder).rglob("*.so") if re.match(r"lib(ggml|llama|mtmd)", f.name)]
    for file in files:
        data = bytearray(file.read_bytes())
        if data[:6] != b"\x7fELF\x02\x01":
            raise ValueError(f"{file} is not a 64-bit library")
        start, = struct.unpack_from("<Q", data, 32)
        size, count = struct.unpack_from("<HH", data, 54)
        segments = [struct.unpack_from("<IIQQQQ", data, start + i * size) for i in range(count)]  # type flags offset address _ length
        offset, length = next((s[2], s[5]) for s in segments if s[0] == 2)
        entries = [struct.unpack_from("<QQ", data, at) for at in range(offset, offset + length, 16)]
        table = next(value for tag, value in entries if tag == STRTAB)
        strings = next(table - s[3] + s[2] for s in segments if s[0] == 1 and s[3] <= table < s[3] + s[5])

        def replace(value, change):
            at = strings + value
            old = bytes(data[at:data.index(0, at)])
            new = change(old.decode()).encode()
            if len(new) > len(old):
                raise ValueError(f"no room for {new} in {file}")
            data[at:at + len(old)] = new.ljust(len(old), b"\0")
            return new.decode()

        for tag, value in entries:
            if tag in (NEEDED, SONAME):
                name = replace(value, lambda old: re.sub(r"^(lib(?:ggml|llama|mtmd)[\w-]*\.so)[.\d]+$", r"\1", old))
                if tag == NEEDED and re.match(r"lib(ggml|llama|mtmd)", name) and not (file.parent / name).exists():
                    raise ValueError(f"{file} needs {name}, which is not there")
            elif tag == RUNPATH:
                replace(value, lambda old: "$ORIGIN")
        file.write_bytes(data)
    return len(files)


if __name__ == "__main__":
    print(fix(sys.argv[1]), "libraries corrected")
