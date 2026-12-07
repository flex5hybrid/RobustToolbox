# SpaceWizards.NetSerializer (vendored)

Source: https://github.com/space-wizards/SpaceWizards.NetSerializer, commit `1eb828a581908f2861b7c6b00e72c37070d85c3f`
(package `SpaceWizards.NetSerializer` 1.1.1, the version the engine referenced before). License: MPL-2.0, see `LICENSE`.
Modified files keep their MPL-2.0 headers.

Vendored so the client can change how the library allocates while reading. Assembly name and version are the
package's (`SpaceWizards.NetSerializer`, 1.1.1.0): content compiled against the package binds to this assembly, and the
public API is a superset of the package's.

The wire format and the serializer type hash must stay those of the package. `RuCMNetworkCompatibilityTest` pins both.

## Changes against the source commit

- `Settings.ObjectFactories`, `Settings.ArrayFactories` (RuCM N1, `Settings.cs`, `Serializer.cs`, `Helpers.cs`,
  `TypeSerializers/GenericSerializer.cs`, `TypeSerializers/ArraySerializer.cs`): static factories the generated readers call instead
  of `RuntimeHelpers.GetUninitializedObject` (classes) and `newarr` (arrays). Without entries the generated IL is the
  source commit's.
