class Fleet < Formula
  desc "Operator CLI for Fleet Manager"
  homepage "https://github.com/jcarcaboso/fleet-manager"
  version "0.17.1"
  license "MIT"

  on_macos do
    depends_on macos: :ventura

    if Hardware::CPU.arm?
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.17.1/fleet-macos-arm64.tar.gz"
      sha256 "72fe7c5e1e2ac7153784ff4764041a645c4ec5d3e9ac16ca5229430ffd2506b0"
    else
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.17.1/fleet-macos-amd64.tar.gz"
      sha256 "54930b0e0c524c898303a707d1b66878d2d0ab8cd6eef9401e975eaa0208bc54"
    end
  end

  on_linux do
    if Hardware::CPU.arm?
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.17.1/fleet-linux-arm64.tar.gz"
      sha256 "305f553fadf31dcb68c89ac6960c4f531f3553b80f1c3be6c6eb4c75f91e7483"
    else
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.17.1/fleet-linux-amd64.tar.gz"
      sha256 "0cd114f6133cf38a2d5048b38e6379cc50fd3281e0fe4a7a19008d9f2f16325e"
    end
  end

  def install
    bin.install "fleet"
  end

  test do
    assert_match "fleet 0.17.1", shell_output("#{bin}/fleet --version")
    system "#{bin}/fleet", "--help"
  end
end
