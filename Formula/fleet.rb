class Fleet < Formula
  desc "Operator CLI for Fleet Manager"
  homepage "https://github.com/jcarcaboso/fleet-manager"
  version "0.16.0"
  license "MIT"

  on_macos do
    depends_on macos: :ventura

    if Hardware::CPU.arm?
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.16.0/fleet-macos-arm64.tar.gz"
      sha256 "31642f88d73f268a1ad508803d132b70920ea46fb0633702833460e5a1920e04"
    else
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.16.0/fleet-macos-amd64.tar.gz"
      sha256 "a9a53a19a81ae6fd39cd5239fa5eebbe3b77f9e8c2382017338314d1f9f92edd"
    end
  end

  on_linux do
    if Hardware::CPU.arm?
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.16.0/fleet-linux-arm64.tar.gz"
      sha256 "1fb9fde78141f8712da30f38e922ec31493051d7a03088d4132d5e0047225a46"
    else
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.16.0/fleet-linux-amd64.tar.gz"
      sha256 "3231754d1ea91357a4c5fecf0ada22c9d836b544939773036f6ae85486d3d757"
    end
  end

  def install
    bin.install "fleet"
  end

  test do
    assert_match "fleet 0.16.0", shell_output("#{bin}/fleet --version")
    system "#{bin}/fleet", "--help"
  end
end
