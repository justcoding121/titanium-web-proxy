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
  version "8.0.11-beta"
  license "MIT"
  on_macos do
    on_arm do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.11-beta/Titanium.Cli-osx-arm64.zip"
      sha256 "03ec4d9ee3e33c2a0eb666f791a365c57b718fb2cf5582a374a2164b14bca0c3"
    end
    on_intel do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.11-beta/Titanium.Cli-osx-x64.zip"
      sha256 "42cc7196481eff7a9eff8633cf6f135d5737e2e2ea053210d0073d92e5a25824"
    end
  end

  on_linux do
    on_arm do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.11-beta/Titanium.Cli-linux-arm64.zip"
      sha256 "dbe48f268b2cde7d735fcccb3bbf4b585ddcab5ecb2c8279f27f32529de24dfc"
    end
    on_intel do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.11-beta/Titanium.Cli-linux-x64.zip"
      sha256 "405c12abfca96b1787f1986abf37db078aac3747546c6f349d2f9f403ad39a59"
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
