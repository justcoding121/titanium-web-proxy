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
  version "8.0.12-beta"
  license "MIT"
  on_macos do
    on_arm do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.12-beta/Titanium.Cli-osx-arm64.zip"
      sha256 "31239e33c50879eb977ee1de883ac13b9a6028969265940064949ead0afd6420"
    end
    on_intel do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.12-beta/Titanium.Cli-osx-x64.zip"
      sha256 "eff184228f9e71dfabe9b9e9384ec1183ecb9d634ca4bf2723c0383593d52042"
    end
  end

  on_linux do
    on_arm do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.12-beta/Titanium.Cli-linux-arm64.zip"
      sha256 "a6352aedeee14a413747a5931b1ad0d1d7f3a2d3e8635075429eb780ccdd3488"
    end
    on_intel do
      url "https://github.com/justcoding121/titanium-web-proxy/releases/download/v8.0.12-beta/Titanium.Cli-linux-x64.zip"
      sha256 "3421f8120d790aed8c38108811737158e27978894ae7b704fbf7a1a756db6439"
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
