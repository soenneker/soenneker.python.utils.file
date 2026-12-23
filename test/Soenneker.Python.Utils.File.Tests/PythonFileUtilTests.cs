using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Soenneker.Python.Utils.File.Abstract;
using Soenneker.Tests.HostedUnit;

namespace Soenneker.Python.Utils.File.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class PythonFileUtilTests : HostedUnitTest
{
    private readonly IFileUtil _fileUtil;

    private readonly IPythonFileUtil _util;

    public PythonFileUtilTests(Host host) : base(host)
    {
        _fileUtil = Resolve<IFileUtil>(true);
        _util = Resolve<IPythonFileUtil>(true);
    }

    [Test]
    public async ValueTask Nested_packages_use_their_full_package_name(CancellationToken cancellationToken)
    {
        string parent = Path.Combine(Path.GetTempPath(), "soenneker-python-file-tests", Guid.NewGuid().ToString("N"));
        string root = Path.Combine(parent, "my_package");
        string features = Path.Combine(root, "features");
        string featureDirectory = Path.Combine(features, "nested");
        string looseDirectory = Path.Combine(root, "scripts");
        string rootModule = Path.Combine(root, "root_module.py");
        string featureModule = Path.Combine(featureDirectory, "feature.py");
        string looseModule = Path.Combine(looseDirectory, "loose.py");

        try
        {
            await Resolve<IDirectoryUtil>(true).Create(featureDirectory, cancellationToken: cancellationToken);
            await Resolve<IDirectoryUtil>(true).Create(looseDirectory, cancellationToken: cancellationToken);
            await _fileUtil.Write(Path.Combine(root, "__init__.py"), string.Empty, cancellationToken: cancellationToken);
            await _fileUtil.Write(Path.Combine(features, "__init__.py"), string.Empty, cancellationToken: cancellationToken);
            await _fileUtil.Write(Path.Combine(featureDirectory, "__init__.py"), string.Empty, cancellationToken: cancellationToken);
            await _fileUtil.Write(rootModule, "from .helpers import parse", cancellationToken: cancellationToken);
            await _fileUtil.Write(featureModule,
                "from .helpers import parse\n    from . import name # keep\nfrom .a.b\timport  thing as item\nfrom ..parent import x\nfrom . import (\nfrom .bad-id import y",
                cancellationToken: cancellationToken);
            await _fileUtil.Write(looseModule, "from .helpers import parse", cancellationToken: cancellationToken);

            await _util.ConvertRelativeImports(root, cancellationToken: cancellationToken);

            (await _fileUtil.Read(rootModule, cancellationToken: cancellationToken)).Should().Contain("from my_package.helpers import parse");
            string rewritten = await _fileUtil.Read(featureModule, cancellationToken: cancellationToken);
            rewritten.ReplaceLineEndings("\n").TrimEnd().Should().Be(
                "from my_package.features.nested.helpers import parse\n    from my_package.features.nested import name # keep\n" +
                "from my_package.features.nested.a.b import thing as item\nfrom ..parent import x\nfrom . import (\nfrom .bad-id import y");
            (await _fileUtil.Read(looseModule, cancellationToken: cancellationToken)).Should().Contain("from .helpers import parse");
        }
        finally
        {
            if (await Resolve<IDirectoryUtil>(true).Exists(parent))
                await Resolve<IDirectoryUtil>(true).Delete(parent);
        }
    }
}
