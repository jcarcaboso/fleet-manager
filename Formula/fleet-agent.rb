class FleetAgent < Formula
  desc "Node agent for Fleet Manager"
  homepage "https://github.com/jcarcaboso/fleet-manager"
  version "0.16.0"
  license "MIT"

  on_macos do
    depends_on macos: :ventura

    if Hardware::CPU.arm?
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.16.0/fleet-agent-macos-arm64.tar.gz"
      sha256 "84ce5497d006150e77a951436437ec5a52cd65c02315a27c637990e8b596a483"
    else
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.16.0/fleet-agent-macos-amd64.tar.gz"
      sha256 "d1a8da5ba543c12b7e092aefad7251e865d73c259f2eafb1ebb57964aef0a7fe"
    end
  end

  on_linux do
    if Hardware::CPU.arm?
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.16.0/fleet-agent-linux-arm64.tar.gz"
      sha256 "a863bc5e44b8781b63dee1786679cc88e3aadef22994f6677d9c4b76cd67fa81"
    else
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.16.0/fleet-agent-linux-amd64.tar.gz"
      sha256 "f3dc9d49ce19fb28d926f5c5d00b4e5055bc0c228a7b04cadd5ac24a7a3029ee"
    end
  end

  def install
    bin.install "fleet-agent"
  end

  def caveats
    <<~EOS
      Enroll the Agent, then install and start its background service:

        fleet-agent enroll --link
        fleet-agent service install

      The service runs its own copy of fleet-agent. After `brew upgrade
      fleet-agent`, run `fleet-agent service install` again to switch it to
      the new version. If an older release runs as a Homebrew service,
      `fleet-agent service install` stops it and replaces it.
    EOS
  end

  test do
    assert_match "fleet-agent 0.16.0", shell_output("#{bin}/fleet-agent --version")
    system "#{bin}/fleet-agent", "--help"
  end
end
