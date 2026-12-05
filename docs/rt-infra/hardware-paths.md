# Portable contiguous comparison

`rtinfra.batch_projection_match` compares consecutive numeric inputs as a byte span when the viewport/tree key and candidate count match. The .NET runtime selects the accelerated implementation supported by the host, and the existing per-row test handles partial changes. Comparison stays bit exact. Neither allocator alignment nor an instruction-set requirement is introduced.

All 62 client tests passed. The 1,024-sprite Clyde record fixture passed both normally and with `DOTNET_EnableHWIntrinsic=0`. Three paired runs at 4,096 sprites showed median changes of +1.9% static and +8.5% moving in ns/sprite. Allocation counts were unchanged. Full match requires reading the contiguous input twice, first during comparison and again when assembling each draw row. The one-pass row path catches changes without that extra scan. Keep the batch path disabled for admission and use the per-row default.

The VM exposes no hardware PMU and no direct rendering device. The measurements do not establish MPKI, IPC, DTLB misses, false sharing, memory stall cycles or the width chosen by JIT on other CPU families. Tests with the runtime's hardware intrinsics disabled establish functional fallback only. Manual prefetch, alignment, native storage and ISA-specific intrinsics were deferred.
