# Homebrew formula template for Titanium CLI (custom tap).
# After each release, bump url + sha256 for the active macOS/Linux arch zip.
# Tap usage:
#   brew tap justcoding121/titanium
#   brew install titanium
#
# Place this file in a homebrew-titanium tap repo as Formula/titanium.rb
# (kept here as the source of truth for CI bump scripts).
#
# Stable (X.Y.Z): omit the version stanza; URLs use a literal /vX.Y.Z/ path so
# Homebrew infers version. Prerelease (X.Y.Z-beta): bump-formula-from-sums.sh
# inserts an explicit version stanza (URL scanning is unreliable for suffixes).

class Titanium < Formula
  desc "MITM and reverse proxy command-line"
  homepage "https://github.com/justcoding121/titanium-web-proxy"
  version "8.0.10-beta"
  license "MIT"
  on_macos do
    on_arm do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.10-beta/Titanium.Cli-osx-arm64.zip"
      sha256 "341ce7de19331ad8c42844b547e72d7cd3d1003714c37334cb505887ddbb1358"
    end
    on_intel do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.10-beta/Titanium.Cli-osx-x64.zip"
      sha256 "d211385a62841810f36b5f9a26abb97c57af0d6d3dd9f9aac7c7c64762aa1480"
    end
  end

  on_linux do
    on_arm do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.10-beta/Titanium.Cli-linux-arm64.zip"
      sha256 "40787ef84ff90184f9f3174a3907762822bb45687419930c0ebb5f7fbe7ca3fd"
    end
    on_intel do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.10-beta/Titanium.Cli-linux-x64.zip"
      sha256 "ca24c7749c6a90f3070b9e4033df5281c24a7c8761ea0421f2f63c78bc306698"
    end
  end

  def install
    # Keep publish layout so @loader_path / $ORIGIN natives resolve next to the binary.
    libexec.install Dir["*"]
    bin.install_symlink libexec/"titanium"
    bin.install_symlink libexec/"twp" if (libexec/"twp").exist?
  end

  test do
    # Assembly versions are numeric (e.g. 7.0.5.0); formula may be 7.0.5-beta.
    assert_match version.to_s.split("-").first, shell_output("#{bin}/titanium version")
  end
end
