using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.ContentPack;
using Robust.Shared.IoC;
using Robust.Shared.Utility;
using Robust.Shared.ViewVariables;

namespace Robust.Client.ResourceManagement
{
    /// <summary>
    ///     Loads the **source code** of a shader.
    /// </summary>
    internal sealed class ShaderSourceResource : BaseResource
    {
        private const string StealthPath = "/Textures/Shaders/stealth.swsl";
        private const string StealthHash = "6DE3FC96A1BB86B0E3FBFFF942859487C317B352E316756C32E9613D603D8D89";

        [ViewVariables]
        internal ClydeHandle ClydeHandle { get; private set; }

        [ViewVariables]
        internal ParsedShader ParsedShader { get; private set; } = default!;

        public override void Load(IDependencyCollection dependencies, ResPath path)
        {
            var manager = dependencies.Resolve<IResourceManager>();

            using (var stream = manager.ContentFileRead(path))
            using (var reader = new StreamReader(stream, EncodingHelpers.UTF8))
            {
                ParsedShader = ParseSource(reader, manager, path);
            }

            ClydeHandle = dependencies.Resolve<IClydeInternal>().LoadShader(ParsedShader, path.ToString());
        }

        public override void Reload(IDependencyCollection dependencies, ResPath path, CancellationToken ct = default)
        {
            var manager = dependencies.Resolve<IResourceManager>();
            ct = ct != default ? ct : new CancellationTokenSource(30000).Token;

            for (;;)
            {
                try
                {
                    using var stream = manager.ContentFileRead(path);
                    using var reader = new StreamReader(stream, EncodingHelpers.UTF8);
                    ParsedShader = ParseSource(reader, manager, path);
                    break;
                }
                catch (IOException ioe)
                {
                    if (!PathHelpers.IsFileInUse(ioe))
                    {
                        throw;
                    }

                    ct.ThrowIfCancellationRequested();

                    Thread.Sleep(3);
                }
            }

            dependencies.Resolve<IClydeInternal>().ReloadShader(ClydeHandle, ParsedShader);
        }

        private static ParsedShader ParseSource(TextReader reader, IResourceManager manager, ResPath path)
        {
            if (path.ToString() != StealthPath)
                return ShaderParser.Parse(reader, manager);

            // Certify the exact input that is parsed, on both initial load and hot reload.
            var source = reader.ReadToEnd();
            using var sourceReader = new StringReader(source);
            var parsed = ShaderParser.Parse(sourceReader, manager);
            parsed.HasVerifiedStealthScreenFootprint = IsVerifiedStealthSource(source);
            return parsed;
        }

        internal static bool IsVerifiedStealthSource(string source) =>
            System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Replace("\r\n", "\n")))) == StealthHash;
    }
}
