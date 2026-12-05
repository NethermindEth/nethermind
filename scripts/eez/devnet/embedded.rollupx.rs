impl Candidate {
    pub async fn start_native(case: &str, world: &eez_testkit::CrossChainWorld) -> Result<Self> {
        let mut env = world.partial_follower_env();
        let (_, block) = env
            .iter_mut()
            .find(|(name, _)| *name == "EEZ_REGISTRY_DEPLOY_BLOCK")
            .context("missing registry deployment block")?;
        *block = world.dep.deploy_block.to_string();
        env.push(("EEZ_CANDIDATE_SEQUENCER_RPC", world.l2_rpc()));
        Self::start(case, &world.cfg.l2_genesis.0, &env).await
    }

    pub async fn verify_snap_bootstrap(&self, reference: &str, transactions: &Value) -> Result<()> {
        let mut settings = self.settings.clone();
        settings["phase"] = json!("after-settled-restart");
        settings["unsafe_transactions"] = transactions.clone();
        bootstrap::verify(self, reference, &settings).await
    }
}
