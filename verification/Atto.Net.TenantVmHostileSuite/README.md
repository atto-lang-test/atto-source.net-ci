# Hostile tenant suite, from .NET

Runs the shared attack table from `atto-source.llvm` (`tests/tenant-vm/hostile-suite`) against the shared
tenant-VM core, embedded in a .NET process. The rules are in that folder's README. While it runs, other threads
force garbage collections and take managed null faults, because the CLR and the core both handle SIGSEGV.

```sh
cmake -S LLVM/tools/tenant-vm -B core && cmake --build core            # libtenantvm
# LLVM/tests/tenant-vm lowers the guest, to lowered/hostile_bounds
TENANT_VM_LIBRARY=$PWD/core/libtenantvm.so dotnet run -c Release -- GUEST SHA256 CASES_TSV
```

Passing does not admit untrusted tenants to this backend. That also needs the Spectre tests and an outside
security review.
